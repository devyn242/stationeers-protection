# ItemProtection - project context for Claude Code

Server-side BepInEx 5 plugin for a Stationeers dedicated server (SSUI v6, game 0.2.6437.27829 beta). Read README.md and NOTES.md first - NOTES.md has the networking findings and TODO list.

## Layout
- `src/Plugin.cs` - config, owner logic, Harmony patches. `src/BaseZones.cs` - base protection zones (cluster detection + build guards). `src/ChatCommands.cs` - /friends, /addfriend, /removefriend, /unclaim, /claim, /public, /private, /owner, /base, /help. `src/PublicThings.cs` - structures shared with /public. `src/DigGuard.cs` - no digging near bases. `src/SpawnPlace.cs` - moves players who would spawn in someone's base. `src/DayLength.cs` - longer days and nights. `src/Inactive.cs` - lists or removes players without a base who stay away. `src/Welcome.cs` - one-time help popup for each player. `src/SpawnGuard.cs` - limits `thing spawn`. `src/ExplosiveGuard.cs` - explosives near other players' buildings, tank connectors. `src/RocketGuard.cs` - rocket controls, data links and launch pads. `src/ScheduledRestart.cs` + `src/RestartClock.cs` - warn, save and restart through AMP's webhook. `src/ItemProtection.csproj` - net472 build.
- `lib/` - local copies of game/BepInEx DLLs (gitignored; copy from the server, see README).
- Game code reference: decompile `Assembly-CSharp.dll` with `ilspycmd` into a scratch dir OUTSIDE the repo. Never commit decompiled code or game DLLs.

## Build
`dotnet build src/ItemProtection.csproj -c Release -o out` (needs the DLLs in `lib/`).

## Rules
- Test with `DryRun=true` first; a bad patch can lock real players out of their own builds.
- Deploying = copy DLL to `BepInEx/plugins/ItemProtection/` and fully restart SSUI + game (no DLL hot reload). Ask the user before restarting if anyone could be connected; check the SSUI log for connected players.
- Never put passwords, SSH keys or server details in committed files. Server access notes live in `CLAUDE.local.md` (gitignored).
- Harmony transpiler in `SenderPatch` is IL-level: re-verify the call site (`ldsfld _hostId; ldloc.2; call HandleGeneralTraffic`) after every game update.

## Working together (more than one person can push)
- `git pull` on `main` before starting. Do your work on a new branch and merge it through a pull request; never force-push `main`.
- Bump the version in `[BepInPlugin]` (`src/Plugin.cs`) for every build that goes on the server, and only deploy commits that are already pushed to `main`.

## Current state (2026-12-31)
- `main` is the only live branch. All other branches so far are fully merged; don't build on them.
- Version 0.16.0 (04ac078) was installed on the live server on 2027-01-01 (rocket guard not tried in game yet; scheduled restarts are on at 10:00 and 22:00 through the AMP webhook, tested end to end with nobody online; the chat warnings and the save with players on are not seen yet). `Inactive.Mode` is `List`: it only logs who would be removed. Protection is ENFORCING (`DryRun = false`).
- To deploy changes, follow "Deploy to the live server" in `CLAUDE.local.md` (only on the server owner's machine).
