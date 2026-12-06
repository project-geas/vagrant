// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.PS1;
using Wol.Engine.World;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Field;

/// <summary>
/// Portable field actor driven by retail events and battle on the 30 Hz clock in map units (y down, 4096 units per turn):
/// position, facing, walk/glide/turn/scale/sway commands, animation clips and queues, bone attachment, sound mix,
/// head look, weapon glow/reach, and PS1 GTE near-camera projection over <see cref="IPortableFieldPresentation"/>.
/// </summary>
public class FieldActor : IBattleActor, IEffectActor
{
    public const int Routing = 0x01, Moving = 0x08, Turning = 0x10, Scaling = 0x20, Animating = 0x80;
    public const int DefaultMoveSpeed = 16, DefaultTurnSpeed = 32;

    /// <summary>Retail map space to engine space: half turn about X, 128 map units per engine metre.</summary>
    public static readonly Matrix4x4 RetailSpaceMatrix = BuildSpaceMatrix(1f / MapConversion.UnitsPerMetre);
    /// <summary>Inverse of <see cref="RetailSpaceMatrix"/>: engine space back to retail map space.</summary>
    public static readonly Matrix4x4 InverseRetailSpaceMatrix = BuildSpaceMatrix(MapConversion.UnitsPerMetre);

    private static Matrix4x4 BuildSpaceMatrix(float scale) => new(
        scale, 0f, 0f, 0f,
        0f, -scale, 0f, 0f,
        0f, 0f, -scale, 0f,
        0f, 0f, 0f, 1f);

    public readonly string Id;
    public readonly int Character;
    public IPortableFieldPresentation? Presentation { get; init; }

    private Vector3 _position;
    private float _facing;
    private bool _attached;
    private readonly Dictionary<int, Vector3> _effectLastSeen = new();
    private readonly ActorSoundMix _soundMix = new();

    public bool Visible;
    public Vector3 Light = -Vector3.One;
    public float Glow;
    public Vector3 GlowTint = Vector3.One;
    public bool Tinted;
    public int ShadowRadius;
    public bool RoomLit = true;
    public bool ShadowShown = true;
    public FieldActor? ParentActor;
    public int ParentBone;
    public bool? WeaponOut;
    public string ScriptClip = "";
    public string SoundClip = "";
    public int SoundFrame = -1;
    public int ScriptFrame = -1;
    public string MoveClip = "";
    public int MoveFrame;
    public int Flags;
    /// <summary>Whether its script holds it: flags last set with bit 2 clear, so its animation does not advance.</summary>
    public bool PoseHeld;

    public Vector3? LookPointValue;
    public FieldActor? LookTargetActor;
    public int LookSpeed = 0x1000;
    public float? HeldYaw;
    public Action<FieldActor, string>? LoadAnimationSet;

    public FieldActor(string id, int character)
    {
        Id = id;
        Character = character;
    }

    public virtual Vector3 MapPosition
    {
        get => Presentation != null && Presentation.HasActor(Id) ? Vector3.Transform(Presentation.ActorPosition(Id), InverseRetailSpaceMatrix) : _position;
        set { if (Presentation != null && Presentation.HasActor(Id)) Presentation.SetActorPosition(Id, Vector3.Transform(value, RetailSpaceMatrix)); else _position = value; }
    }

    public virtual float Facing
    {
        get => Presentation != null && Presentation.HasActor(Id) ? PosMod(-Presentation.ActorHeading(Id) * 4096f / MathF.Tau, 4096f) : _facing;
        set { if (Presentation != null && Presentation.HasActor(Id)) Presentation.SetActorHeading(Id, WrapAngle(-value * MathF.Tau / 4096f)); else _facing = value; }
    }

    public Vector3 MapAngles
    {
        get => Presentation != null && Presentation.TryGetActorShape(Id, out var angles, out _, out _) ? new Vector3(angles.X, -angles.Y, -angles.Z) * 4096f / MathF.Tau : Vector3.Zero;
        set => Rotate(value, false, 0);
    }

    public Vector3 MapScale => Presentation != null && Presentation.TryGetActorShape(Id, out _, out var scale, out _) ? scale : Vector3.One;
    public int SwayCount => Presentation != null && Presentation.TryGetActorShape(Id, out _, out _, out int sway) ? sway : 0;

    public int Waiting
    {
        get
        {
            var doing = Presentation != null && Presentation.HasActor(Id) ? Presentation.ActorActivity(Id) : ActorActivity.None;
            return ((doing & ActorActivity.Routing) != 0 ? Routing : 0)
                | ((doing & ActorActivity.Scaling) != 0 ? Scaling : 0)
                | ((doing & (ActorActivity.Travelling | ActorActivity.Walking)) != 0 ? Moving : 0)
                | ((doing & (ActorActivity.Turning | ActorActivity.Walking | ActorActivity.Arriving)) != 0 ? Turning : 0)
                | ((doing & ActorActivity.Animating) != 0 ? Animating : 0);
        }
    }

    public float FacingToward(Vector3 point)
    {
        var pos = MapPosition;
        return PosMod(3072f - MathF.Atan2(point.Z - pos.Z, point.X - pos.X) * 4096f / MathF.Tau, 4096f);
    }

    protected void PresentCommand(FieldCommand command)
    {
        if (Presentation == null || !Presentation.HasActor(Id)) return;
        Presentation.PresentCommand(default, command with { FrameRate = 30 }, _ => { });
    }

    public void Walk(Vector3 target, float heading, int speed, int turnSpeed)
    {
        float perUnit = (speed < 0 ? DefaultMoveSpeed : speed) * MapConversion.UnitsPerMetre / 128f;
        float perTurn = turnSpeed < 0 ? DefaultTurnSpeed : turnSpeed;
        if (speed == 0 && turnSpeed == 0) perUnit = perTurn = 0;
        var point = Vector3.Transform(target, RetailSpaceMatrix);
        PresentCommand(new ActorWalkTo(Id, point, false, heading >= 0 ? EventConversion.Heading(heading) : null, perUnit, perTurn));
    }

    public void Glide(Vector3 target, int speed)
    {
        if (Presentation == null || !Presentation.HasActor(Id)) { MapPosition = target; return; }
        var point = Vector3.Transform(target, RetailSpaceMatrix);
        PresentCommand(new ActorGlide(Id, point, false, (speed < 0 ? DefaultMoveSpeed : speed) * MapConversion.UnitsPerMetre / 128f));
    }

    public void TurnOver(float heading, int frames) =>
        PresentCommand(new ActorTurn(Id, EventConversion.Heading(heading), 0, frames, 0));

    public void TurnTo(float heading, int direction, float speed)
    {
        if (Presentation == null || !Presentation.HasActor(Id)) { Facing = PosMod(heading, 4096f); return; }
        PresentCommand(new ActorTurn(Id, EventConversion.Heading(heading), -Math.Sign(direction), null, speed < 0 ? DefaultTurnSpeed : speed));
    }

    public void Rotate(Vector3 angles, bool relative, int speed)
    {
        float unit = MathF.Tau / 4096f;
        PresentCommand(new ActorReshape(Id, new Vector3(angles.X * unit, -angles.Y * unit, -angles.Z * unit), relative, Math.Max(0, speed), null, 0));
    }

    public void ScaleTo(Vector3 scale, int frames) =>
        PresentCommand(new ActorReshape(Id, null, false, 0, scale, frames));

    public void Sway(int period) => PresentCommand(new ActorSway(Id, period));

    private ActorClip MakeClip(string clip, int blendFrames, int skipFrames, bool once, bool queue) =>
        new(Id, clip, queue, once ? false : null, blendFrames >= 2 ? blendFrames / 30f : 0, skipFrames > 0 ? skipFrames / EventConversion.FramesPerSecond : 0);

    public string AssignedClip { get; set; } = "";

    public bool Animate(string clip, int blendFrames, int skipFrames = 0, bool once = false)
    {
        if (Presentation == null || !HasClip(clip)) return false;
        AssignedClip = clip;
        return Presentation.PresentCommand(default, MakeClip(clip, blendFrames, skipFrames, once, false), _ => { });
    }

    public void Queue(string clip, int blendFrames)
    {
        if (Presentation != null && HasClip(clip)) PresentCommand(MakeClip(clip, blendFrames, 0, false, true));
    }

    public virtual bool HasClip(string clip)
    {
        if (Presentation == null) return false;
        if (!Presentation.HasActorAnimation(Id, clip) && clip.IndexOf('_') is > 0 and int split && clip[..split] is var set && set is not ("base" or "battle"))
            LoadAnimationSet?.Invoke(this, set);
        return Presentation.HasActorAnimation(Id, clip);
    }

    public virtual int ClipFrame(string clip)
    {
        if (Presentation == null) return 0;
        string current = Presentation.ActorCurrentAnimation(Id);
        bool ended = string.IsNullOrEmpty(current);
        double position = !ended ? Presentation.ActorAnimationPosition(Id) : Presentation.ActorAnimationLength(Id, clip);
        double frame = position * EventConversion.FramesPerSecond;
        return ended ? (int)Math.Round(frame) : (int)frame;
    }

    public int SoundMode => _soundMix.Mode;
    public int SoundPan => _soundMix.Pan;
    public int SoundVolume => _soundMix.Volume;
    public void MixSounds(int mode, int pan, int volume, int frames, int placedPan, int placedVolume) =>
        _soundMix.Mix(mode, pan, volume, frames, placedPan, placedVolume);
    public void StepSounds() => _soundMix.Step();

    public float WeaponReach => Presentation?.ActorWeaponReach(Id) ?? 0f;
    public void GlowWeapon(int grey) => Presentation?.SetActorWeaponGlow(Id, grey);

    public void ProjectAsRetail(float projection, float far) =>
        Presentation?.ProjectActorNear(Id, projection, far, MapConversion.UnitsPerMetre, Ps1GteProjection.Project, Ps1GteProjection.GpuDrops);

    public Matrix4x4 LocalMatrix()
    {
        float unit = MathF.Tau / 4096f;
        var angles = MapAngles;
        var scale = MapScale;
        var rot = Matrix4x4.CreateRotationX(angles.X * unit)
            * Matrix4x4.CreateRotationY(angles.Y * unit)
            * Matrix4x4.CreateRotationZ(angles.Z * unit)
            * Matrix4x4.CreateRotationY((Facing + SwayCount / 2) * unit);
        var mat = Matrix4x4.CreateScale(scale) * rot;
        mat.Translation = MapPosition;
        return mat;
    }

    public virtual void Apply()
    {
        if (Presentation == null) return;
        if (Presentation.HasActor(Id)) Presentation.SetActorVisible(Id, Visible);
        if (ParentActor != null && Presentation.AttachActorToBone(Id, ParentActor.Id, $"b{ParentBone}", LocalMatrix()))
        {
            _attached = true;
            return;
        }
        if (_attached)
        {
            Presentation.DetachActorFromBone(Id);
            _attached = false;
        }
        if (Presentation.HasActor(Id)) Presentation.ApplyActorBody(Id);
    }

    public virtual Vector3 BonePosition(int bone)
    {
        if (Presentation == null) return MapPosition;
        if ((bone & 0xF0) == 0x40 && Presentation.ActorWeaponBoneGlobalTransform(Id, $"b{bone & 0xF}") is { } wt)
            return Vector3.Transform(wt.Translation, InverseRetailSpaceMatrix);
        if (bone >= 0 && Presentation.ActorBoneGlobalTransform(Id, $"b{bone}") is { } bt)
            return Vector3.Transform(bt.Translation, InverseRetailSpaceMatrix);
        return MapPosition;
    }

    public virtual Vector3 BonePoint(int bone, Vector3 local)
    {
        if (Presentation == null) return BonePosition(bone) + local;
        if ((bone & 0xF0) == 0x40 && Presentation.ActorWeaponBoneGlobalTransform(Id, $"b{bone & 0xF}") is { } wt)
            return Vector3.Transform(Vector3.Transform(local, wt), InverseRetailSpaceMatrix);
        if (bone >= 0 && Presentation.ActorBoneGlobalTransform(Id, $"b{bone}") is { } bt)
            return Vector3.Transform(Vector3.Transform(local, bt), InverseRetailSpaceMatrix);
        return BonePosition(bone) + local;
    }

    public virtual Matrix4x4 BoneBasis(int bone)
    {
        if (Presentation != null && (bone & 0xF0) == 0x40 && Presentation.ActorWeaponBoneGlobalTransform(Id, $"b{bone & 0xF}") is { } wt)
        {
            var m = wt * InverseRetailSpaceMatrix;
            m.Translation = Vector3.Zero;
            return Orthonormalize(m);
        }
        if (Presentation != null && bone >= 0 && Presentation.ActorBoneGlobalTransform(Id, $"b{bone}") is { } bt)
        {
            var m = RetailSpaceMatrix * bt * InverseRetailSpaceMatrix;
            m.Translation = Vector3.Zero;
            return m;
        }
        return Matrix4x4.CreateRotationY(-Facing * MathF.Tau / 4096f);
    }

    private static Matrix4x4 Orthonormalize(Matrix4x4 m)
    {
        var x = Vector3.Normalize(new Vector3(m.M11, m.M12, m.M13));
        var y = new Vector3(m.M21, m.M22, m.M23);
        y = Vector3.Normalize(y - Vector3.Dot(y, x) * x);
        var z = Vector3.Cross(x, y);
        return new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f);
    }

    protected static float PosMod(float x, float m) { float r = x % m; return r < 0 ? r + m : r; }
    protected static float WrapAngle(float a)
    {
        a = PosMod(a + MathF.PI, MathF.Tau) - MathF.PI;
        return a;
    }

    // --- IBattleActor / IEnemyActorBody / IFieldActorBody / IEffectActor ---
    string IBattleActor.Id => Id;
    string IEffectActor.Id => Id;
    bool IBattleActor.Visible => Visible;
    int IBattleActor.Flags => Flags;
    bool? IBattleActor.WeaponOut { get => WeaponOut; set => WeaponOut = value; }
    int IBattleActor.Waiting => Waiting;
    double IBattleActor.CurrentAnimationLength => Presentation?.ActorAnimationLength(Id) ?? 0.0;
    Vector3 IFieldActorBody.Position { get => MapPosition; set => MapPosition = value; }
    float IEnemyActorBody.Facing { get => Facing; set => Facing = value; }
    float IEffectActor.Facing => Facing;
    int IEnemyActorBody.Character => Character;
    float? IEnemyActorBody.HeldYaw { get => HeldYaw; set => HeldYaw = value; }
    string IEnemyActorBody.CurrentClip => Presentation?.ActorCurrentAnimation(Id) ?? "";
    bool IEnemyActorBody.ClipEnded => Presentation == null || Presentation.ActorAnimationPosition(Id) >= Presentation.ActorAnimationLength(Id);
    Vector3 IEffectActor.Position(int bone)
    {
        if (Presentation != null && !Presentation.HasActor(Id))
            return _effectLastSeen.TryGetValue(bone, out var last) ? last : Vector3.Zero;
        var pos = bone >= 0 ? BonePosition(bone) : BonePosition(0);
        return _effectLastSeen[bone] = pos;
    }
    Matrix4x4 IEffectActor.BoneBasis(int bone) => BoneBasis(bone);
    Vector3 IEffectActor.BonePoint(int bone, Vector3 offset) => BonePoint(bone, offset);
}
