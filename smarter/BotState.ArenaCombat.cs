using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using CS2GGTrainingAim;
using Vector3 = System.Numerics.Vector3;

namespace BotState;

public partial class BotState
{
    private static readonly TraceOptions RifleSightMask = new() { InteractsWith = Masks.SolidBrushOnly };
    private static readonly TraceOptions KnifeContactMask = new() { InteractsWith = Masks.Shot };
    private readonly Vector _rifleTraceStart = new(0, 0, 0), _rifleTraceEnd = new(0, 0, 0);
    private readonly Vector _knifeTraceStart = new(0, 0, 0), _knifeTraceEnd = new(0, 0, 0);
    private int _rifleSightTick = -1, _rifleSightRemaining;
    private int _knifeTraceTick = -1, _knifeTraceRemaining;

    private static gear_slot_t? ActiveArenaGear(CCSPlayerPawn pawn) =>
        pawn.WeaponServices?.ActiveWeapon?.Value is { IsValid: true } weapon
            ? new CCSWeaponBase(weapon.Handle).VData?.GearSlot : null;

    private static bool IsArenaKnife(gear_slot_t? gear, string? name) =>
        gear == gear_slot_t.GEAR_SLOT_KNIFE || name is "weapon_knife" or "weapon_knife_t" or "weapon_bayonet" ||
        name?.StartsWith("weapon_knife_", StringComparison.Ordinal) == true;

    private static bool HasActiveArenaKnife(CCSPlayerPawn pawn) =>
        IsArenaKnife(ActiveArenaGear(pawn), pawn.WeaponServices?.ActiveWeapon?.Value?.DesignerName);

    private bool IsArenaMeleeRush(int slot) =>
        _parkourPawns.TryGetValue(slot, out var actor) && actor.MeleeRush;

    private nint GetScopedKnifePawn(nint bot) =>
        ArenaOwner(bot) is { } actor &&
        HasActiveArenaKnife(new CCSPlayerPawn(actor.Pawn)) ? actor.Pawn : 0;

    private bool CanReachArenaKnife(ParkourPawn actor, CCSPlayerPawn pawn, Vector3 position,
        CCSPlayerPawn enemy, Vector3 target, float now)
    {
        if (actor.KnifeContact is { } cached && cached.Enemy == enemy.Handle && now < cached.Until &&
            SearchReturn.Near(cached.From, position, 4, 4) && SearchReturn.Near(cached.To, target, 4, 4) &&
            MathF.Abs(cached.EyeHeight - pawn.ViewOffset.Z) < 2) return cached.Hit;
        var hit = TraceArenaKnifeContact(pawn, position, enemy, target);
        if (hit.HasValue)
            actor.KnifeContact = (enemy.Handle, position, target, pawn.ViewOffset.Z, now + .0625f, hit.Value);
        return hit == true;
    }

    private bool? TraceArenaKnifeContact(CCSPlayerPawn pawn, Vector3 position, CCSPlayerPawn enemy, Vector3 target)
    {
        // A conservative swing-length ray must actually hit the target pawn.
        // Feet heights alone miss legs at the lip of a box and accept walls.
        // The pinned Win64 primary swing casts 66 HU from its shoot origin.
        // Leave a small margin for the native subtick shoot-position offset.
        const float reach = 64;
        if (!SearchReturn.Near(position, target, 80, 128)) return false;
        var eye = position + Vector3.UnitZ * pawn.ViewOffset.Z;
        float eyeHeight = enemy.ViewOffset.Z;
        if (!float.IsFinite(eyeHeight) || eyeHeight < 16) return false;
        float lower = target.Z + 10, upper = target.Z + eyeHeight - 4;
        Span<float> heights = [Math.Clamp(eye.Z, lower, upper), target.Z + eyeHeight * .6f, lower];
        if (_knifeTraceTick != Server.TickCount) { _knifeTraceTick = Server.TickCount; _knifeTraceRemaining = 12; }
        _knifeTraceStart.X = eye.X; _knifeTraceStart.Y = eye.Y; _knifeTraceStart.Z = eye.Z;
        for (int i = 0; i < heights.Length; i++)
        {
            if (i > 0 && MathF.Abs(heights[i] - heights[0]) < 2) continue;
            if (_knifeTraceRemaining == 0) return null;
            _knifeTraceRemaining--;
            var direction = new Vector3(target.X, target.Y, heights[i]) - eye;
            var end = eye + direction * MathF.Min(1, reach / MathF.Max(direction.Length(), .001f));
            _knifeTraceEnd.X = end.X; _knifeTraceEnd.Y = end.Y; _knifeTraceEnd.Z = end.Z;
            if (Trace.TraceEndShape(_knifeTraceStart, _knifeTraceEnd, pawn, KnifeContactMask).HitEntity()?.Handle == enemy.Handle)
                return true;
        }
        return false;
    }

    private bool RifleRayClear(CCSPlayerPawn pawn, Vector3 from, Vector3 to)
    {
        _rifleTraceStart.X = from.X; _rifleTraceStart.Y = from.Y; _rifleTraceStart.Z = from.Z;
        _rifleTraceEnd.X = to.X; _rifleTraceEnd.Y = to.Y; _rifleTraceEnd.Z = to.Z;
        return Trace.TraceEndShape(_rifleTraceStart, _rifleTraceEnd, pawn, RifleSightMask).Fraction >= .999f;
    }

    private bool RifleShotBlocked(ParkourPawn actor, CCSPlayerPawn pawn, Vector3 position, CCSPlayerPawn enemy, Vector3 target, float now)
    {
        if (actor.RifleShot is { } cached && cached.Enemy == enemy.Handle && now < cached.Until &&
            SearchReturn.Near(cached.From, position, 12, 8) && SearchReturn.Near(cached.To, target, 12, 8))
            return cached.Blocked;
        if (_rifleSightTick != Server.TickCount) { _rifleSightTick = Server.TickCount; _rifleSightRemaining = 8; }
        if (_rifleSightRemaining < 2) return false;
        _rifleSightRemaining -= 2;
        var eye = position + Vector3.UnitZ * pawn.ViewOffset.Z;
        bool blocked = !RifleRayClear(pawn, eye, target + Vector3.UnitZ * enemy.ViewOffset.Z) &&
            !RifleRayClear(pawn, eye, target + Vector3.UnitZ * enemy.ViewOffset.Z * .65f);
        actor.RifleShot = (enemy.Handle, position, target, now + .125f, blocked);
        return blocked;
    }
}
