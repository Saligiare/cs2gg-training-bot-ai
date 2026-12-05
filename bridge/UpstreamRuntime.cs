namespace CS2GGTrainingAim;

internal static class UpstreamRuntime {
    public static readonly string[] RequiredPlugins=["BotAI","BotAimImprover","BotControllerImpl","BotState"];
    private static readonly HashSet<string> OtherSettings=["sv_auto_adjust_bot_difficulty","sv_compute_per_bot_difficulty","nav_pathfind_multithread","nav_test_path_return","nav_pathfind_inadmissable_heuristic_factor","nav_smooth_spring_yaw_rotation_speed","nav_smooth_spring_yaw_threshold","nav_potentially_visible_dot_tolerance","npcsolve_path_lookahead_const","npcsolve_path_lookahead_dist","pvs_flowtype","sv_shared_team_pvs","ai_use_visibility_cache","nav_max_view_distance","nav_max_vis_delta_list_length","rr_followup_maxdist"];
    public static IEnumerable<(string Name,string Value)> ReadSettings(IEnumerable<string> lines) {
        foreach(var raw in lines) {
            var line=raw.Split("//",2)[0].Trim();var separator=line.IndexOfAny([' ','\t']);
            if(separator<=0)continue;
            var name=line[..separator];var value=line[(separator+1)..].Trim();
            if(!(name.StartsWith("bot_",StringComparison.Ordinal)||name=="custom_bot_difficulty"||OtherSettings.Contains(name))||value.Length==0||value.IndexOfAny([';','"','\r','\n'])>=0)continue;
            yield return(name,value);
        }
    }
}
