# CS2GG Training Bot AI

The Smarter-Bot adaptation used by CS2GG Training's local arena drills. It coordinates bot handoff after placement, pursuit through native navigation, short jumps and climbs, and return to native combat. The baseline is [ed0ard/CS2-Smarter-Bot at ae672d36](https://github.com/ed0ard/CS2-Smarter-Bot/commit/ae672d36ab3ba0717bc921187d0aa44786b8a864). Thanks to ed0ard, XBribo, and the upstream maintainers.

这是 CS2GG Training 跑图练习使用的机器人 AI 适配源码，包含入场交权、区域追击、攀跳和原生战斗恢复。公开版配有自编测试地图数据，可独立构建和验证。

## Build

Install the .NET SDK pinned in [global.json](global.json), Python 3.11 or newer, and curl. For the tests, use Node.js 22. Run from the repository root:

```sh
python3 scripts/build.py
node --test scripts/*.test.mjs tests/*.test.mjs
```

The build verifies the upstream CounterStrikeSharp and Bot Improver downloads using [manifest.json](manifest.json). It writes both managed plugins to `dist/addons/counterstrikesharp/plugins/` and records input and output checksums in `dist/build-info.json`. Use `--css-archive` and `--bot-archive` for local copies of the pinned ZIPs.

On Windows, with Git, CMake, and a C++ build environment available:

```powershell
python botcontroller/build.py --output dist/BotController.dll
```

The native adapter builder fetches the pinned BotController and submodules, applies the project patch, and builds its Windows DLL. Cross-building also requires an xwin CMake toolchain and host `protoc` 3.21.8. See [integration.md](integration.md) for the runtime layout and handoff contract.

## Source and data

- `smarter/` is the modified AGPL-3.0 Smarter-Bot plugin. `bridge/` is the CS2GG CounterStrikeSharp integration, also AGPL-3.0.
- `botcontroller/` contains the native input adapter patch and build script, with its upstream license.
- `integration/` shows the game-script side of the Training handoff. `profiles/` generates the training difficulty profile from an upstream input.
- `data/sample.json` defines a synthetic two-polygon map for public builds. Use `--data-dir` with your own authorized data for real maps. [Input formats and sources](data/README.md)

This is a source preview. Its default output has synthetic data and is intended for build and test. A Training release should identify the matching source tag, deployed dependency and data inputs, and artifact SHA-256. Windows/CS2 behavior requires its own play test.

To inspect the exact Smarter-Bot delta, run:

```sh
python3 scripts/upstream-diff.py > smarter-changes.patch
```

The base license and notices are in [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md). See [CONTRIBUTING.md](CONTRIBUTING.md) for reporting issues and proposing changes.
