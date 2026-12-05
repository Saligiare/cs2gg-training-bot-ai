using System.Numerics;

namespace BotState;

// Brush-only planning lanes can be reused across bots. The executor checks
// the current world again before a launch.
internal sealed class SmarterGroundLaneCache(int lifetimeTicks = 0)
{
    private const int MaximumEntries=4096;
    private int _tick=int.MinValue;
    private readonly Dictionary<(Vector3 From,Vector3 To),(int Tick, bool Result)> _lanes=[];
    public bool MayWalk(int tick, Vector3 from, Vector3 to) => !_lanes.TryGetValue((from,to), out var cached) ||
        tick < cached.Tick || tick-cached.Tick>lifetimeTicks || cached.Result;
    public bool Query(int tick,Vector3 from,Vector3 to,Func<bool> query)
    {
        if(tick!=_tick)
        {
            if (lifetimeTicks == 0 || tick < _tick || _lanes.Count >= MaximumEntries) _lanes.Clear();
            _tick=tick;
        }
        var key=(from,to);
        if(_lanes.TryGetValue(key,out var cached) && tick-cached.Tick<=lifetimeTicks)return cached.Result;
        bool result=query();
        if(_lanes.Count<MaximumEntries)_lanes[key]=(tick,result);
        return result;
    }
}
