using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace CS2GGTrainingAim;

internal sealed record NativePathLayout(int Index, int Length, int Ladder)
{
    // The path builder gets the Path object and clears the active ladder.
    internal const string ResetSignature =
        "4D 8D BE ? ? ? ? 41 C6 86 ? ? ? ? 00 49 8B 07 33 F6 49 8B CF 49 89 B6 ? ? ? ? FF 50 08";
    // The path follower tests the segment count against zero and takes its address.
    internal const string FollowSignature =
        "44 39 B6 ? ? ? ? 0F 84 ? ? ? ? 4C 8D A6 ? ? ? ? 44 38 B6 ? ? ? ? 74";
    internal const string ReadSegmentSignature =
        "44 3B BE ? ? ? ? 7D 14 49 63 C7 48 8D 0C C5 ? ? ? ? 48 03 C8 48 8D 0C CE EB 03 49 8B CE E8 ? ? ? ? F2 0F 10 00 F2 0F 11 86";
    internal const int Capacity = 256;
    internal const int SegmentStride = 0x48;

    public static unsafe NativePathLayout Resolve(int index, nint reset, nint follow, nint readSegment)
    {
        if (reset == 0 || follow == 0)
            throw new InvalidOperationException("CCSBot native path signatures unresolved.");
        var layout = Decode(index, new ReadOnlySpan<byte>((void*)reset, 33), new ReadOnlySpan<byte>((void*)follow, 28));
        if (readSegment == 0) return layout;

        var caller = new ReadOnlySpan<byte>((void*)readSegment, 45);
        if (!Matches(caller, ReadSegmentSignature) ||
            BinaryPrimitives.ReadInt32LittleEndian(caller[3..]) != layout.Length ||
            BinaryPrimitives.ReadInt32LittleEndian(caller[16..]) * 8 != layout.Length - Capacity * SegmentStride)
            return layout;

        int relative = BinaryPrimitives.ReadInt32LittleEndian(caller[33..]);
        var accessor = new ReadOnlySpan<byte>((void*)(readSegment + 37 + relative), 5);
        return accessor.SequenceEqual(new byte[] { 0x48, 0x8d, 0x41, 0x2c, 0xc3 })
            ? layout with { ReadsEndpoint = true } : layout;
    }

    private bool ReadsEndpoint { get; init; }

    public static NativePathLayout Decode(int index, ReadOnlySpan<byte> reset, ReadOnlySpan<byte> follow)
    {
        if (!Matches(reset, ResetSignature) || !Matches(follow, FollowSignature))
            throw new InvalidOperationException("Unsupported CCSBot path instructions.");

        int firstSegment = BinaryPrimitives.ReadInt32LittleEndian(reset[3..]) + sizeof(long);
        int ladder = BinaryPrimitives.ReadInt32LittleEndian(reset[26..]);
        int length = BinaryPrimitives.ReadInt32LittleEndian(follow[3..]);
        if (index is < 0x4900 or > 0x6000 || index % 8 != 0 ||
            length != index - 0x78 || length != BinaryPrimitives.ReadInt32LittleEndian(follow[16..]) ||
            firstSegment != length - Capacity * SegmentStride || ladder != index + 0x78)
            throw new InvalidOperationException("CCSBot path instructions disagree with the live schema.");
        return new(index, length, ladder);
    }

    private static bool Matches(ReadOnlySpan<byte> bytes, string signature)
    {
        var tokens = signature.Split(' ');
        if (bytes.Length < tokens.Length) return false;
        for (int i = 0; i < tokens.Length; i++)
            if (tokens[i] != "?" && bytes[i] != Convert.ToByte(tokens[i], 16))
                return false;
        return true;
    }

    // The ladder traversal copies Segment::ladder into this field. It can
    // remain set while the bot is making progress through a completed path.
    public bool HasActiveLadder(nint bot) => Marshal.ReadIntPtr(bot + Ladder) != 0;

    public bool CanReadPoints => ReadsEndpoint;

    public IReadOnlyList<Vector3>? ReadRemainingPoints(nint bot)
    {
        if (!ReadsEndpoint) return null;
        int count = Marshal.ReadInt32(bot + Length), next = Marshal.ReadInt32(bot + Index);
        if (count is <= 0 or > Capacity || next < 0 || next >= count) return null;
        var points = new List<Vector3>();
        for (int i = next; i < count; i++)
        {
            nint address = bot + Length - (Capacity - i) * SegmentStride + 0x2c;
            var point = new Vector3(ReadFloat(address), ReadFloat(address + 4), ReadFloat(address + 8));
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z)) return null;
            points.Add(point);
        }
        return count == Marshal.ReadInt32(bot + Length) && next == Marshal.ReadInt32(bot + Index) ? points : null;
    }

    public (int Index, Vector3? Endpoint) ActivePath(nint bot)
    {
        int count = Marshal.ReadInt32(bot + Length);
        int next = Marshal.ReadInt32(bot + Index);
        if (count is <= 0 or > Capacity || next < 0 || next >= count)
            return (-1, null);
        if (!ReadsEndpoint) return (next, null);

        // Path::Segment::pos follows how/type, ladder and link data. The
        // Windows path follower uses the same 0x48 stride and 0x2c offset.
        nint address = bot + Length - (Capacity - count + 1) * SegmentStride + 0x2c;
        var endpoint = new Vector3(ReadFloat(address), ReadFloat(address + 4), ReadFloat(address + 8));
        bool stable = count == Marshal.ReadInt32(bot + Length) && next == Marshal.ReadInt32(bot + Index);
        if (!stable) return (-1, null);
        return (next, float.IsFinite(endpoint.X) && float.IsFinite(endpoint.Y) && float.IsFinite(endpoint.Z) ? endpoint : null);
    }

    public (int Index, Vector3? Position) ActiveWaypoint(nint bot)
    {
        int count = Marshal.ReadInt32(bot + Length);
        int index = Marshal.ReadInt32(bot + Index);
        if (count is <= 0 or > Capacity || index < 0 || index >= count) return (-1, null);
        if (!ReadsEndpoint) return (index, null);
        nint address = bot + Length - (Capacity - index) * SegmentStride + 0x2c;
        var point = new Vector3(ReadFloat(address), ReadFloat(address + 4), ReadFloat(address + 8));
        if (count != Marshal.ReadInt32(bot + Length) || index != Marshal.ReadInt32(bot + Index)) return (-1, null);
        return (index, float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z) ? point : null);
    }

    private static float ReadFloat(nint address) => BitConverter.Int32BitsToSingle(Marshal.ReadInt32(address));
}
