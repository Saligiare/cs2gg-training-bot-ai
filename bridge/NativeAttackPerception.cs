using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;

namespace CS2GGTrainingAim;

internal static class NativeAttackPerception
{
    internal const string AttackSignature =
        "48 85 D2 0F 84 ? ? ? ? 48 89 5C 24 08 57 48 83 EC 30 48 8B 05 ? ? ? ? 48 8B FA 48 8B D9 80 78 58 00";
    // Windows server.dll SHA-256 7e88b23196b0a746d99c7c622f947b96c25de61cc4d921d8dda79e515c4b48a8.
    // Attack at RVA 0x2c2a40 calls this void(bot, enemy) setter at 0x2c2a88.
    // The setter records the entity handle and acquisition time. Entering
    // the attack state and replacing the route are separate later effects.
    private const string SetEnemySignature =
        "48 89 5C 24 08 57 48 83 EC 20 4C 8B C2 48 8B D9 8B 89 00 5A 00 00 33 D2 BF FF 7F 00 00 83 F9 FF 74 ? 4C 8B 15 ? ? ? ? 4D 85 D2 74";

    public static nint VisibleTarget(CCSBot bot) => bot.IsEnemyVisible &&
        bot.Enemy.Value is { IsValid: true, LifeState: 0 } enemy ? enemy.Handle : 0;

    public static bool CanResume(CCSBot bot, nint target) => target != 0 && VisibleTarget(bot) == target;

    public static Action<nint, nint, bool> Bind()
    {
        var setEnemy = new MemoryFunctionVoid<nint, nint>(SetEnemySignature);
        if (setEnemy.Handle == 0)
            throw new InvalidOperationException("CCSBot enemy setter signature unresolved.");
        var zombie = ConVar.Find("bot_zombie")
            ?? throw new InvalidOperationException("CCSBot perception guard bot_zombie is unavailable.");

        return (bot, enemy, alreadyObserved) =>
        {
            if (alreadyObserved) { setEnemy.Invoke(bot, enemy); return; }
            // Preserve Attack's checks before the setter. The target comes
            // from the native Attack argument, never a managed player lookup.
            if (enemy == 0 || zombie.GetPrimitiveValue<bool>()) return;
            var weapon = new CCSBot(bot).Player?.WeaponServices?.ActiveWeapon.Value;
            if (weapon is { IsValid: true } && new CCSWeaponBase(weapon.Handle).InReload) return;
            setEnemy.Invoke(bot, enemy);
        };
    }
}
