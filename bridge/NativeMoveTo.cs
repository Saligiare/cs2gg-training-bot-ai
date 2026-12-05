using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace CS2GGTrainingAim;

// Decode the live Windows MoveTo thunk and its state transition before reading
// the active state. Re-entering the same state calls Exit/Enter again in CS2.
internal sealed record NativeMoveTo(int State, int Goal, int Route, int CurrentState)
{
    internal const string IdleSignature = "48 8D 91 20 02 00 00 E9 ? ? ? ?";
    private const int IdleState = 0x220;
    private static readonly byte[] WindowsThunk = Convert.FromHexString(
        "F20F1002F20F1181E80200008B4208488D91E00200008981F0020000448981F4020000E9");
    private static readonly byte[] TransitionPrefix = Convert.FromHexString(
        "48895C240848896C24104889742418574883EC30488B02488BD9488BCA488BFAFF5018488B8B");

    public static bool TryTransition(ReadOnlySpan<byte> thunk, out int relative)
    {
        relative = 0;
        if (thunk.Length < 40 || !thunk[..36].SequenceEqual(WindowsThunk)) return false;
        relative = BinaryPrimitives.ReadInt32LittleEndian(thunk[36..40]);
        return true;
    }

    public static NativeMoveTo Decode(ReadOnlySpan<byte> thunk, ReadOnlySpan<byte> transition)
    {
        if (!TryTransition(thunk, out _) || transition.Length < 248 ||
            !transition[..38].SequenceEqual(TransitionPrefix) ||
            !transition.Slice(199, 3).SequenceEqual(Convert.FromHexString("488B8B")) ||
            !transition.Slice(220, 11).SequenceEqual(Convert.FromHexString("488B07488BD3488BCFFF10")) ||
            !transition.Slice(241, 3).SequenceEqual(Convert.FromHexString("4889BB")))
            throw new InvalidOperationException("Unsupported CCSBot state transition; navigation disabled.");

        int current = BinaryPrimitives.ReadInt32LittleEndian(transition[38..42]);
        if (current != BinaryPrimitives.ReadInt32LittleEndian(transition[202..206]) ||
            current != BinaryPrimitives.ReadInt32LittleEndian(transition[244..248]) ||
            current < 0x300 || current > 0x1000 || current % 8 != 0)
            throw new InvalidOperationException("Inconsistent CCSBot active-state offsets; navigation disabled.");
        return new(0x2E0, 0x2E8, 0x2F4, current);
    }

    public static unsafe NativeMoveTo Resolve(nint function, nint idle)
    {
        if (function == 0) throw new InvalidOperationException("CCSBot::MoveTo signature unresolved.");
        var thunk = new ReadOnlySpan<byte>((void*)function, 40);
        if (!TryTransition(thunk, out int relative))
            throw new InvalidOperationException("Unsupported CCSBot::MoveTo thunk.");
        nint transition = function + 40 + relative;
        if (idle == 0 || !TryIdleTransition(new ReadOnlySpan<byte>((void*)idle, 12), out int idleRelative) ||
            idle + 12 + idleRelative != transition)
            throw new InvalidOperationException("Unsupported CCSBot::Idle transition.");
        return Decode(thunk, new ReadOnlySpan<byte>((void*)transition, 248));
    }

    internal static bool TryIdleTransition(ReadOnlySpan<byte> thunk, out int relative)
    {
        relative = 0;
        if (thunk.Length < 12 || !thunk[..8].SequenceEqual(Convert.FromHexString("488D9120020000E9"))) return false;
        relative = BinaryPrimitives.ReadInt32LittleEndian(thunk[8..12]);
        return true;
    }

    public bool IsIdle(nint bot) => bot != 0 && Marshal.ReadIntPtr(bot + CurrentState) == bot + IdleState;

    public bool IsActiveGoal(nint bot, float x, float y, float z, int route)
        => bot != 0 && Marshal.ReadIntPtr(bot + CurrentState) == bot + State && MatchesGoal(bot, x, y, z, route);

    public bool MatchesGoal(nint bot, float x, float y, float z, int route)
    {
        return Marshal.ReadInt32(bot + Route) == route &&
            ReadFloat(bot + Goal) == x && ReadFloat(bot + Goal + 4) == y && ReadFloat(bot + Goal + 8) == z;
    }

    private static float ReadFloat(nint pointer) => BitConverter.Int32BitsToSingle(Marshal.ReadInt32(pointer));
}
