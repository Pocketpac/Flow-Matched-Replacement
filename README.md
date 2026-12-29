# Flow-Matched Replacement

A BepInEx mod for MineMogul that swaps compatible conveyor pieces in place and matches the flow direction of the belt already on the ground.

## Install

Tested with MineMogul 0.4.0.10 (Steam, Windows x64) and [BepInEx 5.4.23.5 for Unity Mono](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.5).

1. Install BepInEx in the folder that contains MineMogul.exe.
2. Download the [v1.9.0 ZIP](Flow-Matched-Replacement-1.9.0.zip) and extract FlowMatchedReplacement.dll into BepInEx/plugins.
3. Launch MineMogul through Steam. Enable one conveyor replacement mod at a time.

## Use

- Aim a compatible replacement belt at an existing piece. The blue preview marks an in-place swap and shows the matching direction.
- Click once for one piece. Hold place for about a third of a second to replace connected pieces of the same starting type in both directions, using available replacements across inventory stacks. Release to stop.
- Use the game's variant selector to choose both walls, left wall only, or right wall only for straight walled belts. A batch of wall-style changes follows the starting wall style.
- Compatible pieces include straight belts, mirrored corners, uphill and downhill ramps, short ledges, and some splitters, mergers, and sorters. A replacement must fit and preserve compatible connections.

## Build from source

Run the PowerShell build script with the path to your MineMogul install. It references your local game and BepInEx assemblies and writes FlowMatchedReplacement.dll to the build folder.

## Credits

Designed and playtested by Pocketpac. Code and documentation generated using OpenAI Codex. Thanks to aveld2's [Replace Buildables](https://www.nexusmods.com/minemogul/mods/141) for inspiring this project.
