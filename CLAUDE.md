# ItemProtection - project context for Claude Code

Server-side BepInEx 5 plugin for a Stationeers dedicated server (SSUI v5, game 0.2.6437.27829 beta). Read README.md and NOTES.md first - NOTES.md has the networking findings and TODO list.

## Layout
- `src/Plugin.cs` - config, owner logic, Harmony patches. `src/BaseZones.cs` - base protection zones (cluster detection + build guards). `src/ChatCommands.cs` - /friends, /addfriend, /removefriend, /unclaim, /owner, /base, /help. `src/Welcome.cs` - one-time help popup for each player. `src/ItemProtection.csproj` - net472 build.
- `lib/` - local copies of game/BepInEx DLLs (gitignored; copy from the server, see README).
- Game code reference: decompile `Assembly-CSharp.dll` with `ilspycmd` into a scratch dir OUTSIDE the repo. Never commit decompiled code or game DLLs.

## Build
`dotnet build src/ItemProtection.csproj -c Release -o out` (needs the DLLs in `lib/`).

## Rules
- Test with `DryRun=true` first; a bad patch can lock real players out of their own builds.
- Deploying = copy DLL to `BepInEx/plugins/ItemProtection/` and fully restart SSUI + game (no DLL hot reload). Ask the user before restarting if anyone could be connected; check the SSUI log for connected players.
- Never put passwords, SSH keys or server details in committed files. Server access notes live in `CLAUDE.local.md` (gitignored).
- Harmony transpiler in `SenderPatch` is IL-level: re-verify the call site (`ldsfld _hostId; ldloc.2; call HandleGeneralTraffic`) after every game update.

## Current state (2026-12-21)
- Live server runs the build from this repo's `base-zones` work plus the `P_Pulse` fix and `LegacyOwners` migration; protection is ENFORCING (`DryRun = false`).
- To deploy changes, follow "Deploy to the live server" in `CLAUDE.local.md`.
