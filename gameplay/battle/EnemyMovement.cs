// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Games.Vagrant.Field;
using Order = Wol.Games.Vagrant.Battle.EnemyOrder;
using Body = Wol.Games.Vagrant.Battle.EnemyBodyCommand;
using Mind = Wol.Games.Vagrant.Battle.EnemyMind;

namespace Wol.Games.Vagrant.Battle;

/// <summary>
/// Portable enemy movement, steering, flying, hopping, platform riding, body dispatch, and scripted walks
/// (BATTLE.PRG 0x800e6f9c / 0x800deefc / 0x80075554 / 0x800e5308).
/// </summary>
public sealed partial class EnemyController
{
    private const int Cruise = BattleNavGrid.Cruise;
    private int _claimed;
    private int _issued;

    public void ResetClaimed() => _claimed = 0;

    private static Vector3 Placed(BattleFighter k) => k.Index != 0 && k.BodyBusy && k.Mind != null ? k.Mind.Bound : k.Body!.Position;
    private int TileFree(BattleFighter c, (int X, int Z) t) => _nav.TileFree(c, t, _host.AllCombatants, Placed);
    private bool Walkable(BattleFighter c, (int X, int Z) tile) => TileFree(c, tile) > 0;
    private int Ahead(BattleFighter c, int d) => _nav.Ahead(c, d, c.Body!.Position, _host.AllCombatants, Placed);
    private bool WalkFree(BattleFighter c, int d) => _nav.WalkFree(c, d, c.Body!.Position, _host.AllCombatants, Placed);
    private bool FlyFree(BattleFighter c, int d) => _nav.FlyFree(c, d, c.Body!.Position, _host.ActivePlatforms, _host.AllCombatants, k => k.Body!.Position);
    private int Occupied(BattleFighter c, int d, int scale) => _nav.Occupied(c, d, scale, c.Body!.Position, _host.ActivePlatforms, _host.AllCombatants, k => k.Body!.Position);
    private bool Free(BattleFighter c, int d, bool flyer) => flyer ? FlyFree(c, d) : WalkFree(c, d);
    private int StepFloor(BattleFighter c, int h) => _nav.StepFloor(c.Mind!.Tile, h, d => FlyFree(c, d));

    private int Legal(BattleFighter c, (int X, int Z) from, (int X, int Z) to, int d)
    {
        var m = c.Mind!;
        (int X, int Z)? chasePos = m.Mode == 1 && At(m.ChaseTarget) is { } t ? ((int)t.Body!.Position.X, (int)t.Body.Position.Z) : null;
        return m.StepLegal(from, to, d, _nav, dir => Ahead(c, dir), chasePos);
    }

    private void Steer(BattleFighter c, int h, int mode)
    {
        var m = c.Mind!;
        var p = c.Body!.Position;
        int faceAngle = At(m.FaceTarget) is { } face ? Angle(p.X - face.Body!.Position.X, p.Z - face.Body.Position.Z) : (int)MathF.Round(c.Body.Facing);
        bool flyer = mode >= 2;
        int code = m.Steer(
            h, mode, (int)p.X, (int)p.Z, faceAngle, _nav, _host.Content,
            d => Free(c, d, flyer),
            wall => Ahead(c, wall) is var a && a != 0 ? At(a - 1)?.Mind : null,
            (from, to, d) => Legal(c, from, to, d),
            t => TileFree(c, t),
            Roll,
            (chance, kind) => Look(c, chance, kind));
        if (code == -1) Face(c);
        else if (code > 0) Issue(c, code);
    }

    private bool Look(BattleFighter c, int chance, int kind)
    {
        var m = c.Mind!;
        var order = m.Order;
        bool looking = m.LookAround(chance, kind, m.Mode, Roll);
        m.Order = order;
        if (looking) m.Command = Body.Stand;
        return looking;
    }

    public void Issue(BattleFighter c, int code)
    {
        var m = c.Mind!;
        m.Command = code switch
        {
            5 or 7 => Body.Walk, 8 => Body.Glide, 9 or 10 => Body.Fly, 13 => Body.Warp, 14 => Body.Leap, 11 => Body.Land, 12 => Body.Rise, _ => Body.Stand,
        };
        _issued = code;
        if (code == 5) m.Direction = (short)(m.Direction << 9);
        if (code is 11 or 12)
        {
            m.Aground = 0;
            m.LeapTile = m.Tile;
            if (code == 11) _nav.Reserve(m.LeapTile, true);
            m.Command = code == 11 ? Body.Land : Body.Rise;
        }
        if (code == 14 && m.AimLeap14(_nav, c.Index != 0)) _nav.Reserve(m.LeapTile, true);
    }

    private void Move(BattleFighter c, int mode, int h)
    {
        switch (c.Gait)
        {
            case Gait.Fly:
                if (mode == 0) FlyTo(c);
                else FlyAlong(c, h);
                break;
            case Gait.Hop:
                if (mode == 0) Hop(c);
                else HopAlong(c, h);
                break;
            default:
                if (mode == 0) WalkTo(c);
                else WalkAlong(c, h);
                break;
        }
    }

    private void WalkTo(BattleFighter c)
    {
        var m = c.Mind!;
        if (m.Riding != 0) { Ride(c); return; }
        if (m.Goal == m.Tile) { Face(c); return; }
        m.GoalPoint = (m.Goal.X * 128 + 64, m.Goal.Z * 128 + 64);
        Head(c, Centre(m.Goal, c.Body!.Position.Y));
    }

    private void Head(BattleFighter c, Vector3 point)
    {
        var m = c.Mind!;
        m.Away = false;
        m.Nearer = true;
        if (m.Raised) { RaisedEdges(c); return; }
        var way = Waypoint(c, point);
        if (m.Riding != 0) return;
        m.Direction = (int)c.Body!.FacingToward(way);
        Issue(c, 7);
    }

    private void WalkAlong(BattleFighter c, int h)
    {
        var m = c.Mind!;
        if (m.Raised) { RaisedEdges(c); return; }
        if (m.Riding != 0) { Ride(c); return; }
        m.CrossesZones = true;
        _nav.ResetProbe(m);
        Steer(c, h & 0xFFF, 1);
    }

    private void RaisedEdges(BattleFighter c)
    {
        var m = c.Mind!;
        int index = m.Tile.Z * _nav.Width + m.Tile.X;
        bool walled = _nav.Walls != null && (uint)index < (uint)_nav.Walls.Length;
        byte saved = walled ? _nav.Walls![index] : (byte)0;
        if (walled)
        {
            int bits = saved, y = (int)c.Body!.Position.Y;
            for (int d = 0; d < 8; d++)
                if ((bits >> d & 1) != 0 && y < _nav.FloorOf((m.Tile.X + Directions[d].X, m.Tile.Z + Directions[d].Z))) bits &= ~(1 << d);
            _nav.Walls![index] = (byte)bits;
        }
        var (gx, gz) = m.GoalPoint;
        Steer(c, Angle((short)(int)c.Body!.Position.X - gx, (short)(int)c.Body.Position.Z - gz) & 0xFFF, 0);
        if (walled) _nav.Walls![index] = saved;
        if (_issued is 5 or 7) { m.Run = false; m.Plain = true; }
    }

    private bool OnFoot(BattleFighter c, int h, bool toGoal)
    {
        int action = c.Mind!.CheckOnFoot(toGoal, _nav, TileFree(c, c.Mind.Tile) > 0);
        if (action == 0) return false;
        if (action == 2) { Unclaim(c); Issue(c, 11); return true; }
        if (toGoal) WalkTo(c); else WalkAlong(c, h);
        return true;
    }

    private void Unclaim(BattleFighter c)
    {
        var m = c.Mind!;
        if (_nav.InBounds(m.LeapTile)) _nav.Reserve(m.LeapTile, false);
        if (m.Riding != 0) _claimed &= -(1 << (_claimed & 31));
        m.Raised = false;
    }

    private void FlyAlong(BattleFighter c, int h)
    {
        var m = c.Mind!;
        if (OnFoot(c, h, false)) return;
        if (m.Pace() is not { } pace) { Face(c); return; }
        m.Grounded = true;
        Steer(c, h, 3);
        if (_issued == 5) h = (short)m.Direction;
        else if (_issued != 7) { Unclaim(c); Face(c); return; }
        m.Course = m.ComputeAscendCourse(h, StepFloor(c, h), (int)c.Body!.Position.Y, _host.Content);
        if (!m.Airborne) { Issue(c, 12); return; }
        m.Aground = 0;
        Issue(c, pace.Code);
    }

    private void FlyTo(BattleFighter c)
    {
        var m = c.Mind!;
        if (OnFoot(c, 0, true)) return;
        if (!m.Airborne) { Issue(c, 12); return; }
        m.Grounded = true;
        if (m.Pace() is not { } pace) { Face(c); return; }
        int spd = (int)(pace.Speed * FieldSession.PaceFor(c));
        var p = c.Body!.Position;
        int x = (int)p.X, y = (int)p.Y, z = (int)p.Z, gx = m.Goal.X * 128 + 64, gz = m.Goal.Z * 128 + 64;
        int toward = Angle(x - gx, z - gz) & 0xFFF;
        if (m.Descends && Mind.Apart(m.Tile, m.Goal) < 2 && (_nav.Cell(m.Goal) & 0x40) != 0 && At(m.ChaseTarget) is { } target)
        {
            int ty = (int)target.Body!.Position.Y, fl = _nav.FloorOf(m.Tile);
            int t = ty >= fl ? fl + Cruise : _nav.Ceiling != 0 && _nav.Ceiling >= ty ? _nav.Ceiling : ty;
            if (Math.Abs(t - y) < spd)
            {
                int ox = m.Tile.X * 128 + 64, oz = m.Tile.Z * 128 + 64, b = (3072 - Angle(x - ox, z - oz)) & 0xFFF;
                m.Course = new Vector3(Math.Abs(x - ox) < spd ? ox : ((x << 12) + spd * Cos(b)) / 4096, t, Math.Abs(z - oz) < spd ? oz : ((z << 12) + spd * Sin(b)) / 4096);
                Issue(c, 8);
                return;
            }
            m.Course = new Vector3(0, t - y, 0);
            if (t - y > 0 && Occupied(c, 0, 0) != 0) m.Course = Vector3.Zero;
            Issue(c, pace.Code);
            return;
        }
        if (m.Goal == m.Tile)
        {
            if (!m.Descends || Occupied(c, 0, 0) != 0) { Face(c); return; }
            int s3 = Cruise + ((_nav.Cell(m.Goal) & 0x20) != 0 ? 0 : _nav.FloorOf(m.Goal));
            float ey = s3 - y;
            if (At(m.FaceTarget) is { } on && TileOf(on) == m.Goal) ey = on.Body!.Position.Y - (on.Mind?.Head ?? 128) / 2f - y;
            if (ey > 0 && s3 < y + spd) ey = 0;
            m.Course = new Vector3(Math.Abs(gx - x) < spd ? 0 : gx - x, ey, Math.Abs(gz - z) < spd ? 0 : gz - z);
            Issue(c, pace.Code);
            return;
        }
        Steer(c, toward, 2);
        if (_issued == 5)
        {
            int h = (short)m.Direction;
            int a = (3072 - h) & 0xFFF;
            m.Course = StepFloor(c, h) + Cruise < y ? new Vector3(0, -4096, 0) : new Vector3(Cos(a), 0, Sin(a));
            Issue(c, pace.Code);
            return;
        }
        if (_issued != 7) return;
        int arcCode = m.ComputeFlyArc(x, y, z, gx, gz, toward, spd, pace.Code, StepFloor(c, toward), _nav, _host.Content);
        if (arcCode < 0) FlyAlong(c, toward);
        else Issue(c, arcCode);
    }

    private bool Hover(BattleFighter c)
    {
        if (!c.Mind!.ShouldLandHover(TileFree(c, c.Mind.Tile) > 0)) return false;
        Unclaim(c);
        Issue(c, 11);
        return true;
    }

    private void HopAlong(BattleFighter c, int h)
    {
        c.Mind!.AimHopAlong(h, _nav, _host.Content, t => TileFree(c, t));
        Hop(c);
    }

    private void Hop(BattleFighter c)
    {
        var p = c.Body!.Position;
        int code = c.Mind!.StepHop(c, (int)p.X, (int)p.Z, _nav, _host.Content, t => TileFree(c, t));
        if (code == 0) Face(c);
        else if (code == 1) WalkTo(c);
        else Issue(c, code);
    }

    private void Ride(BattleFighter c)
    {
        var m = c.Mind!;
        if (_host.PlatformUnder(c.Body!.Position) >= 0)
        {
            m.Dock = null;
            _claimed &= ~(1 << m.Riding);
            m.Riding = 0;
            m.Command = Body.Stand;
            return;
        }
        int i = m.Dock is { } dock ? Docked((dock.X, dock.Z), false) : -1;
        if (i < 0) { Face(c); return; }
        var n = _host.Docks[i].Access;
        if (TileFree(c, n) <= 0) { Face(c); return; }
        m.Dock = null;
        _claimed &= ~(1 << ((i >> 1) + 2));
        m.Riding = 0;
        m.LeapTile = n;
        Issue(c, 14);
    }

    private int Docked((int X, int Z) tile, bool access)
    {
        var docks = _host.Docks;
        for (int i = 0; i < docks.Count; i++)
        {
            if ((access ? docks[i].Access : docks[i].Dock) != tile || _host.PlatformState(i >> 1) is not { Off: false } platform) continue;
            if (((int)platform.Now.X >> 7, (int)platform.Now.Z >> 7) == docks[i].Dock) return i;
        }
        return -1;
    }

    private (int X, int Z) Aim(BattleFighter c, BattleFighter t)
    {
        var m = c.Mind!;
        int p = _host.PlatformUnder(t.Body!.Position);
        if (p < 0 || !(m.Routes || (m.Moves & 0x38) != 0) || _host.PlatformState(p) is not { } platform) return TileOf(t);
        var docks = _host.Docks;
        var bound = ((int)platform.Bound.X >> 7, (int)platform.Bound.Z >> 7);
        if (2 * p + 1 >= docks.Count) return TileOf(t);
        return docks[2 * p].Dock == bound ? docks[2 * p].Access : docks[2 * p + 1].Dock == bound ? docks[2 * p + 1].Access : docks[2 * p].Access;
    }

    private Vector3 Waypoint(BattleFighter enemy, Vector3 point)
    {
        var (target, boarded) = enemy.Mind!.ResolveWaypoint(
            enemy.Body!.Position, point, enemy.Index != 0, ref _claimed,
            _host.TileZone, _host.ZoneLink,
            t => Docked(t, true),
            p => _host.PlatformState(p) is { Waited: >= 0 },
            Partner);
        if (boarded) Face(enemy);
        return target;
    }

    private (int X, int Z, int Platform) Partner((int X, int Z) tile)
    {
        var docks = _host.Docks;
        for (int i = 0; i < docks.Count; i++)
        {
            if (docks[i].Access != tile) continue;
            int j = (i & 1) == 0 ? i + 1 : i - 1;
            if (j < docks.Count) return (docks[j].Dock.X, docks[j].Dock.Z, j >> 1);
        }
        return (tile.X, tile.Z, 0);
    }

    private void Drive(BattleFighter enemy)
    {
        var m = enemy.Mind!;
        if (enemy.BodyBusy) return;
        if (enemy.Suspended || m.Held || enemy.Has(BattleStatus.Paralysis) || !_host.CanDriveBody) return;
        _nav.ResetProbe(m);
        m.Zone = m.Passage = _nav.Cell(m.Tile) & 15;
        _issued = -1;
        m.BodyTurn = m.Plain = false;
        switch (m.Order)
        {
            case Order.Stand: m.Command = Body.Stand; break;
            case Order.Turn: m.Command = Body.Turn; break;
            case Order.Path: m.Command = Body.Stand; Move(enemy, 0, 0); break;
            case Order.Away: m.Command = Body.Stand; Move(enemy, 1, (int)m.Heading); break;
            case Order.Fly: m.Course = new Vector3(m.FlyTo.X, m.FlyTo.Y, m.FlyTo.Z); m.Command = Body.Glide; break;
        }
        Post(enemy);
    }

    public void Post(BattleFighter enemy) => enemy.Mind!.PostCommand(enemy.Body!.Facing, _issued);

    public void Embody(BattleFighter enemy)
    {
        var actor = enemy.Body!;
        var m = enemy.Mind!;
        bool walked = false;
        m.TurningInPlace = false;
        m.Settled = false;
        if (m.Raised && m.Jump == 0 && _host.PlatformUnder(actor.Position) < 0) m.Raised = false;
        if (m.Jump != 0) StepJump(enemy);
        else if (enemy.Mover is { Busy: true } falling)
        {
            falling.Step(null, walk: true);
            if (!falling.Busy) { _nav.Reserve(m.LeapTile, false); _host.PlayPose(enemy, 1, 6); }
        }
        else if (enemy.HopState != 0)
        {
            if (enemy.HopState == 1 && !_host.Materialising(enemy))
            {
                actor.Position = enemy.HopTo;
                if (At(m.FaceTarget) is { } faced) actor.Facing = actor.FacingToward(faced.Body!.Position);
                _host.Materialise(enemy, appear: true);
                if (_host.PlayPose(enemy, 21, 8, once: true) is { } set) actor.Queue($"{set}_22", 8);
                enemy.HopState = 2;
            }
            if (enemy.HopState == 2 && !_host.Materialising(enemy)) { _host.PlayPose(enemy, 1, 6); enemy.HopState = 0; _nav.Reserve(TileOf(enemy), false); }
        }
        else if (!Settle(enemy) && m.Posted)
        {
            m.Posted = false;
            Gaze(enemy);
            walked = Dispatch(enemy);
        }
        if (!walked && _host.WalkingContains(enemy) && enemy.Mover is { Busy: false } && !m.Airborne && m.Command is Body.Walk or Body.Stand or Body.Turn)
        {
            _host.WalkingRemove(enemy);
            enemy.Mover?.Halt();
        }
        if (!walked && !m.TurningInPlace && !m.Airborne && !enemy.BodyBusy)
        {
            int now = Pose(enemy);
            if (now is >= 13 and <= 16) { Pose(enemy, 6, 10); Queue(enemy, 1, 10); }
            else if (now is 17 or 18) Pose(enemy, 1, 10);
        }
        actor.Facing = m.StepTurn(actor.Facing);
        var (update, heldYaw) = m.StepTwist(Pose(enemy), actor.Facing);
        if (update) actor.HeldYaw = heldYaw;
    }

    private bool Dispatch(BattleFighter enemy)
    {
        var m = enemy.Mind!;
        var actor = enemy.Body!;
        int easing = enemy.Girth > 128 ? 20 : 30;
        switch (m.Command)
        {
            case Body.Stand or Body.Turn when m.Code == 2:
                if (_host.WalkingRemove(enemy)) enemy.Mover?.Halt();
                if (Pose(enemy) is not (99 or 199)) Pose(enemy, m.FaceTarget < 16 ? 1 : 6, 16);
                m.TurnFrames = 0;
                return false;
            case Body.Stand when m.Code == 6:
                m.SetTwist(-4, 0, m.CodeValue, 64);
                return false;
            case Body.Turn when m.Code == 7:
                m.SetTwist(-4, 0, (short)m.CodeValue, 4096);
                return false;
            case Body.Turn when m.Code == 3:
                if (m.Twists) { m.TwistMode = -4; m.PitchTarget = m.Pitch; m.TwistTarget = m.Twist; m.TwistRate = 0; }
                actor.Facing = m.AimTurn(actor.Facing, Mind.WrapAngle((short)m.CodeValue - (int)MathF.Round(actor.Facing)), -1, enemy.Girth < 128 ? 32 : 128);
                TurnPose(enemy, (short)m.CodeValue);
                return false;
            case Body.Turn when m.Code == 4:
            {
                m.SetTwist(-3, 0, m.CodeValue, easing);
                int d = Mind.WrapAngle(m.CodeValue - (int)MathF.Round(actor.Facing)), spd = Math.Max(1, (int)m.TurnRate);
                actor.Facing = m.AimTurn(actor.Facing, d, Math.Abs(d) / spd + (Math.Abs(d) % spd != 0 ? 1 : 0), 0);
                TurnPose(enemy, m.CodeValue);
                return false;
            }
            case Body.Walk:
                m.SetTwist(-2, 0, 0, easing);
                return Stride(enemy, m.Direction);
            case Body.Leap:
                Leap(enemy);
                return false;
            case Body.Warp:
                Warp(enemy);
                return false;
            case Body.Fly:
                Fly(enemy);
                return false;
            case Body.Land or Body.Rise:
                StartSettling(enemy, m.Command == Body.Land);
                return false;
            case Body.Glide:
            {
                int x = (int)MathF.Round(actor.Position.X), y = (int)MathF.Round(actor.Position.Y), z = (int)MathF.Round(actor.Position.Z);
                int vx = (short)((int)m.Course.X - x), vy = (short)((int)m.Course.Y - y), vz = (short)((int)m.Course.Z - z);
                int facing = At(m.FaceTarget) is { } faced ? Angle((int)faced.Body!.Position.X - x, (int)faced.Body.Position.Z - z) + 2048 : Angle(vx, vz) + 2048;
                actor.Position = new Vector3((short)(x + vx), (short)(y + vy), (short)(z + vz));
                actor.Facing = m.AimTurn(actor.Facing, Mind.WrapAngle((facing & 0xFFF) - ((int)MathF.Round(actor.Facing) & 0xFFF)), 12, 0);
                return false;
            }
        }
        return false;
    }

    private void TurnPose(BattleFighter enemy, int angle)
    {
        var m = enemy.Mind!;
        if (m.Airborne) return;
        int d = Mind.WrapAngle(angle - (short)(int)MathF.Round(enemy.Body!.Facing));
        if (d == 0) return;
        m.TurningInPlace = true;
        if (Pose(enemy) is 117 or 118) return;
        Pose(enemy, d >= 0 ? 17 : 18, 10);
    }

    public static int Pose(BattleFighter enemy)
    {
        string clip = enemy.Body?.CurrentClip ?? "";
        int split = clip.LastIndexOf('_');
        return split >= 0 && int.TryParse(clip[(split + 1)..], out int number) ? number : -1;
    }

    private bool Pose(BattleFighter enemy, int number, int blend)
    {
        if (enemy.Mind is { Airborne: true } && number is 1 or 6) number = 8;
        if (Pose(enemy) == number) return true;
        return _host.PlayPose(enemy, number, enemy.Girth >= 128 ? blend * 2 : blend) != null;
    }

    private static void Queue(BattleFighter enemy, int number, int blend)
    {
        foreach (string set in enemy.Set != "base" ? new[] { enemy.Set, "base" } : new[] { "base" })
            if (enemy.Body!.HasClip($"{set}_{number}")) { enemy.Body.Queue($"{set}_{number}", blend); return; }
    }

    private bool Stride(BattleFighter enemy, int heading)
    {
        var actor = enemy.Body!;
        var m = enemy.Mind!;
        if (enemy.Mover is not { } mover) return false;
        int? targetHeading = At(m.FaceTarget) is { } t ? (int)actor.FacingToward(t.Body!.Position) : null;
        var plan = m.ComputeStride(heading, (int)actor.Position.X, (int)actor.Position.Z, actor.Facing, enemy.Girth, targetHeading, _nav, _host.Content);
        if (!plan.Valid) return false;
        if (plan.Nudge) { Nudge(enemy, plan.NudgeX, plan.NudgeZ); return true; }
        mover.WalkSpeed = plan.Speed;
        mover.Pace = FieldSession.PaceFor(enemy);
        if (plan.AimTurnNeeded)
        {
            actor.Facing = m.AimTurn(actor.Facing, plan.TurnDelta, plan.TurnFrames, 0);
            if (enemy.Girth >= 129 && Math.Abs((short)m.TurnLeft / 32) is var n && m.TurnFrames < n) m.TurnFrames = n;
        }
        mover.Step(heading & 0xFFF, walk: true);
        if (!_host.WalkingContains(enemy) || enemy.Runs != plan.Run)
        {
            if (!plan.Run || _host.PlayPose(enemy, FieldPlayer.Run, 4) == null) _host.PlayPose(enemy, FieldPlayer.Walk, 4);
            enemy.Runs = plan.Run;
            _host.WalkingAdd(enemy);
        }
        return true;
    }

    private void Nudge(BattleFighter enemy, int dx, int dz)
    {
        var actor = enemy.Body!;
        var next = actor.Position + new Vector3(dx, 0, dz);
        if (_host.FloorAt(next) is not { } floor || _host.Solid(next)) return;
        actor.Position = floor - actor.Position.Y >= FieldPlayer.FallHeight ? next : next with { Y = floor };
    }

    private void Leap(BattleFighter enemy)
    {
        var m = enemy.Mind!;
        var actor = enemy.Body!;
        _host.WalkingRemove(enemy);
        m.SetTwist(-2, 0, 0, enemy.Girth > 128 ? 20 : 30);
        int x = (int)MathF.Round(actor.Position.X), z = (int)MathF.Round(actor.Position.Z), cx = m.LeapTile.X * 128 + 64, cz = m.LeapTile.Z * 128 + 64;
        int facing = Angle(cx - x, cz - z) + 2048;
        int code = m.Code;
        if (code == 11) code = (m.JumpMarks & 0x40) != 0 ? 14 : (m.JumpMarks & 0x20) != 0 ? 18 : 11;
        if (code == 11) m.JumpSet = 1;
        else if (code == 14) m.JumpMarks = m.JumpMarks & 0x9F | 0x40;
        else { m.JumpMarks |= 0x60; Pose(enemy, 31, 8); }
        var (launched, cry, nextFacing) = m.LaunchJump(m.CodeValue, facing, enemy.Index, actor.Position, actor.Facing, JumpFloor(cx, cz));
        if (launched)
        {
            if (cry) _host.PlayActorSound(enemy, $"c{actor.Character:X2}_12_p128");
            Pose(enemy, 47, 4);
            actor.Facing = nextFacing;
        }
        StepJump(enemy);
    }

    public int JumpFloor(int x, int z)
    {
        int h = _host.Sample(x, z) << 17 >> 17;
        foreach (var (_, _, tx, tz, bottom, resting) in _host.CrateObjects)
            if (resting && tx == x >> 7 && tz == z >> 7 && (int)bottom - 128 < h) h = (int)bottom - 128;
        return h;
    }

    private int AirFloor(int x, int y, int z)
    {
        short sample = _host.Sample(x, z);
        if (sample < 0) return -3000;
        int h = JumpFloor(x, z);
        if ((_host.TileAttributes(x >> 7, z >> 7) >> 17 & 1) != 0 && h >= 0) h = 3000;
        foreach (var platform in _host.ActivePlatforms)
        {
            int ex = (int)platform.X, ez = (int)platform.Z, top = (int)platform.Y;
            if (ex - 64 <= x && x < ex + 64 && ez - 64 <= z && z < ez + 64 && top >= y - 256) { if (top < h) h = top; break; }
        }
        return h;
    }

    private void StepJump(BattleFighter enemy)
    {
        var actor = enemy.Body!;
        int under = _host.PlatformUnder(actor.Position);
        int? PlatformLanding(int nx, int ny, int nz)
        {
            int idx = 0;
            foreach (var _ in _host.ActivePlatforms) idx++;
            for (int i = idx - 1; i >= 0; i--)
            {
                if (i == under || _host.PlatformState(i) is not { Off: false } platform) continue;
                int ex = (int)platform.Now.X, ez = (int)platform.Now.Z, top = (int)platform.Now.Y;
                if (ex - 64 <= nx && nx < ex + 64 && ez - 64 <= nz && nz < ez + 64 && ny - 128 <= top && top < ny) return top;
            }
            return null;
        }
        actor.Position = enemy.Mind!.StepJump(
            enemy.Index, enemy.Girth, actor.Position,
            (x, z) => _host.CeilingAt(x, z), PlatformLanding, AirFloor,
            (num, blend) => Pose(enemy, num, blend),
            _nav.Reserve, TileOf(enemy));
    }

    private void Warp(BattleFighter enemy)
    {
        var m = enemy.Mind!;
        var actor = enemy.Body!;
        var spot = Centre(m.LeapTile, 0);
        if (_host.FloorAt(spot) is not { } landing) return;
        _nav.Reserve(m.LeapTile, true);
        enemy.HopTo = spot with { Y = landing };
        m.Bound = enemy.HopTo;
        enemy.HopState = 1;
        _host.Materialise(enemy, appear: false);
        if (_host.PlayPose(enemy, 19, 8, once: true) is { } set) actor.Queue($"{set}_20", 8);
    }

    private void Fly(BattleFighter enemy)
    {
        var m = enemy.Mind!;
        var actor = enemy.Body!;
        m.SetTwist(-2, 0, 0, enemy.Girth > 128 ? 20 : 30);
        int speed = m.Code == 10 ? (m.FlagsB == 32 ? m.SpeedB : m.SpeedA) : (m.FlagsB == 16 ? m.SpeedB : m.SpeedA);
        speed = (int)(speed * FieldSession.PaceFor(enemy));
        var (nx, ny, nz) = Normalise((int)m.Course.X, (int)m.Course.Y, (int)m.Course.Z);
        int x = (int)MathF.Round(actor.Position.X), y = (int)MathF.Round(actor.Position.Y), z = (int)MathF.Round(actor.Position.Z);
        int facing = At(m.FaceTarget) is { } t ? Angle((int)t.Body!.Position.X - x, (int)t.Body.Position.Z - z) + 2048 : Angle(nx, nz) + 2048;
        long s = (long)speed << 12;
        int dx = (int)(nx * s / (1 << 24)), dy = (int)(ny * s / (1 << 24)), dz = (int)(nz * s / (1 << 24));
        actor.Position = new Vector3((short)(x + dx), (short)(y + dy), (short)(z + dz));
        m.Airborne = true;
        m.JumpMarks |= 0x20;
        actor.Facing = m.AimTurn(actor.Facing, Mind.WrapAngle((facing & 0xFFF) - ((int)MathF.Round(actor.Facing) & 0xFFF)), 12, 0);
        int pose = s <= 0 ? 8 : dy < -2 ? 38 : dy < 3 ? 37 : 40;
        if (Pose(enemy) != pose) Pose(enemy, pose, 4);
        _host.WalkingAdd(enemy);
    }

    private void StartSettling(BattleFighter enemy, bool landing)
    {
        var m = enemy.Mind!;
        int cx = m.LeapTile.X * 128 + 64, cz = m.LeapTile.Z * 128 + 64;
        int ty = landing ? Ground(cx, cz) : _nav.FloorOf(m.LeapTile) + Cruise;
        Vector3? facePos = At(m.FaceTarget) is { } t ? t.Body!.Position : null;
        var (newPos, immediate, pose, queuedPose, landed) = m.StartSettling(enemy.Body!.Position, enemy.Body.Facing, landing, ty, facePos, _host.Content);
        if (immediate)
        {
            enemy.Body.Position = newPos;
            if (landed) _nav.Reserve(TileOf(enemy), false);
            Pose(enemy, pose, 8);
            return;
        }
        Pose(enemy, pose, 8);
        if (queuedPose is { } q) Queue(enemy, q, 8);
    }

    private int Ground(int x, int z)
    {
        short sample = _host.Sample(x, z);
        if (sample == -32768) return -3000;
        int h = (sample & 0x7FFF) << 17 >> 17;
        foreach (var (_, _, tx, tz, bottom, resting) in _host.CrateObjects)
            if (resting && tx == x >> 7 && tz == z >> 7 && (int)bottom - 128 < h) h = (int)bottom - 128;
        if ((_host.TileAttributes(x >> 7, z >> 7) >> 17 & 1) != 0 && h >= 0) h = 3000;
        return h;
    }

    private bool Settle(BattleFighter enemy)
    {
        bool ended = Pose(enemy) != 10 || enemy.Body!.ClipEnded;
        var (active, newPos, pose, landed) = enemy.Mind!.StepSettle(enemy.Body!.Position, _host.ActivePlatforms, ended);
        if (!active) return false;
        enemy.Body.Position = newPos;
        if (landed) _nav.Reserve(TileOf(enemy), false);
        if (pose is { } p) Pose(enemy, p, 8);
        return true;
    }

    public bool ScriptedWalk(string id, int x, int z)
    {
        var c = _host.CombatantById(id);
        if (c == null) return false;
        c.PassingThrough = true;
        if (c.Mind is not { } m) return false;
        ReleaseToken(c);
        BattlePlanner.Show(c, 0);
        BattlePlanner.Show(c, 0x40);
        if (m.Script == null)
        {
            c.Mover ??= _host.CreateMover(c);
            m.Script = m.Walker();
            m.Script.ScriptPoint = (x, z);
            m.Held = true;
        }
        else
        {
            (m.StepHeight, m.StepReach, m.Routes, m.Detour) = (320, 3, true, 0);
            m.ScriptPoint = (x, z);
        }
        return true;
    }

    public bool Scripted(string id)
    {
        var c = _host.CombatantById(id);
        if (c?.Mind?.Script is not { } walk) return false;
        if (TileOf(c) != walk.Goal) return true;
        c.PassingThrough = false;
        return false;
    }

    public void StepScripted()
    {
        var fighters = _host.Fighters(includeHidden: true);
        foreach (var c in fighters)
        {
            if (c.Dead || c.Mind is not { } own) continue;
            if (own.Script is { } walk) c.Mind = walk;
            try { if (c.Mind.Posted || c.BodyBusy || own.Script != null) Embody(c); }
            finally { c.Mind = own; }
        }
        foreach (var c in fighters)
        {
            if (c.Dead || c.Mind is not { Script: { } walk } own) continue;
            if (walk.Posted || c.BodyBusy) continue;
            c.Mind = walk;
            try
            {
                if (walk.LeapHold != 0) walk.LeapHold--;
                if ((walk.Detour >> 5 & 0x7F) != 0) walk.Detour -= 1u << 5;
                walk.Pause = 0;
                walk.Wades = true;
                walk.Run = walk.CrossesZones = walk.Wary = false;
                walk.FaceTarget = 16;
                walk.Tile = TileOf(c);
                walk.Zone = walk.Passage = _nav.Cell(walk.Tile) & 15;
                _nav.ResetProbe(walk);
                var (gx, gz) = walk.ScriptPoint;
                int x = (ushort)(int)c.Body!.Position.X, z = (ushort)(int)c.Body.Position.Z;
                bool done;
                walk.Command = Body.Stand;
                walk.BodyTurn = false;
                if (c.Gait == Gait.Walk || c == _host.Ashley)
                {
                    long dx = (short)(gx - x), dz = (short)(gz - z);
                    done = dx * dx + dz * dz < 1024;
                    if (!done && walk.Riding != 0) Ride(c);
                    else if (!done)
                    {
                        walk.Goal = (gx >> 7, gz >> 7);
                        Head(c, new Vector3(gx, c.Body.Position.Y, gz));
                    }
                }
                else
                {
                    done = walk.Goal == walk.Tile;
                    if (!done)
                    {
                        walk.Goal = (gx >> 7, gz >> 7);
                        Move(c, 0, 0);
                    }
                }
                walk.PostCommand(c.Body.Facing, _issued);
                if (done)
                {
                    own.Script = null;
                    own.Held = false;
                    (own.Airborne, own.Aground, own.Settling, own.SettleFrames, own.SettleLeft, own.SettleFacing, own.SettleTo, own.Settled) =
                        (walk.Airborne, walk.Aground, walk.Settling, walk.SettleFrames, walk.SettleLeft, walk.SettleFacing, walk.SettleTo, walk.Settled);
                    (own.Twist, own.Pitch, own.TwistMode, own.PitchTarget, own.TwistTarget, own.TwistRate) =
                        (walk.Twist, walk.Pitch, walk.TwistMode, walk.PitchTarget, walk.TwistTarget, walk.TwistRate);
                    (own.TurnFrames, own.TurnLeft, own.Code, own.CodeValue, own.Posted, own.Command, own.Direction) =
                        (walk.TurnFrames, walk.TurnLeft, walk.Code, walk.CodeValue, walk.Posted, walk.Command, walk.Direction);
                    (own.LeapTile, own.Bound, own.Course) = (walk.LeapTile, walk.Bound, walk.Course);
                }
            }
            finally { c.Mind = own; }
        }
    }
}
