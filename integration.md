# Runtime integration

Use the versions in [manifest.json](manifest.json) with a compatible Windows CS2 build. Metamod loads BotController, BotVision, then CounterStrikeSharp at server startup. The CounterStrikeSharp plugin folders hold the managed BotState and CS2GGTrainingAim outputs together with the upstream BotAI, BotAimImprover, and BotRandomizer plugins from the pinned Bot Improver distribution. Match the BotController adapter and its gamedata to the game build. The managed build output has the plugin-relative paths used by CounterStrikeSharp.

The [host helper](integration/TrainingAimAi.mjs) sends the Training commands to an authorized local game/server command transport. Insert it into a host that owns placement and refreshes bot references when pawns change.

1. Probe the current map with `cs2gg_aim_probe` and feed the corresponding `cs2gg_aim_ai_receipt` into `receive()`.
2. Stage region outlines before `cs2gg_aim_start`. Each start has an epoch scoped to the current probe nonce.
3. After placing a pawn, call `actor()` with its slot and position. The helper tracks the placement generation until a matching `cs2gg_aim_actor_bound` is received.
4. Use `pause()` and `stop()` for session transitions. The managed bridge exposes movement ownership and target capabilities to BotState.

The [host tests](tests/host-integration.test.mjs) contain executable examples for the command and receipt protocol. Verify movement and plugin startup in a disposable local Windows CS2 session before distributing a new runtime bundle.
