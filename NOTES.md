# Engineering notes (read this before changing anything)

## Key findings about Stationeers' networking (build 0.2.6437.27829)
1. **Server code is in `Assembly-CSharp.dll`**, decompiled with `ilspycmd`. Client actions arrive as `ProcessedMessage<T>.Process(long hostId)` on the server (`MoveToSlotMessage`, `SwapSlotsMessage`, `MoveToWorldMessage`, `MergeStackablesMessage`, `UseStackableMessage`, `SortContentsMessage`, `InteractionMessage`, `RequestInteractionToServer`, `AttackWithMessage`, `CreateStructureMessage`, ...). These are our Harmony prefix points.
2. **`hostId` is useless as shipped.** `NetworkManager.ReceiveEvents` calls `HandleGeneralTraffic(_hostId, ...)` and `_hostId` is `-1` on a server. `SenderPatch` is a transpiler that replaces that `ldsfld _hostId` with `ldloc.3` (the RakNet GUID `num3`), which equals `Client.connectionId`. Then `Client.Find(hostId).ClientId` is the sender's real Steam ID. If the transpiler finds no matching call site it logs an error and the plugin falls back to guessing the actor from the items involved (`RootParentHuman`).
3. **Game bug: structure owner is wrong.** `InventoryManager.UsePrimaryComplete` sends `CreatorSteamId = (ulong)ParentBrain.ReferenceId` (e.g. `294`), not a Steam ID. So every player-built structure on an unpatched server has a garbage `OwnerClientId`. Fixes in this plugin:
   - `P_CreateStructure` overwrites `CreatorSteamId` with the verified sender before the game uses it.
   - `ResolveOwner` maps legacy small values back to `Brain.ClientId` via `Thing.Find<Brain>(id)`.
   - Brains are replaced when a player respawns, so an old brain id can stop resolving. `General.LegacyOwners` (`294:7656...`) maps such ids by hand and is checked before the Brain lookup. The zone scan (`BaseZones.Build`) also rewrites legacy owners on counted parts (Wall/Frame) to the resolved Steam ID, so those survive in the save; other structures keep resolving through `ResolveOwner` each time.
   - `CableGun` has the same bug (`PlaceCableRunMessage.CreatorSteamId = ParentBrain.ReferenceId`); `P_PlaceCableRun` fixes it the same way.
   - **Why the brain id:** it is a game bug, not a design. On the host/single-player path `UsePrimaryComplete` passes `ParentBrain.ClientId` (the Steam ID); only the client->server message sends `ParentBrain.ReferenceId`. Field names (`CreatorSteamId`, save `OwnerSteamId`) say Steam ID. Checked every game read of `OwnerClientId` (build 0.2.6437.27829): construction-event copies (never read back), save/load, `Human`/`Entity` lookups by client id (humans only carry real Steam IDs), hydroponics (parameter unused). Nothing maps a structure owner back to a Brain, so Steam ID owners break nothing, and removing the plugin later leaves host-style owners.
   - `Entity.GetClientEntity(steamId)` (player list / days lived) returns the first Entity with that owner, so the plugin must never give a creature a player's Steam ID: `MaybeClaim` skips `Entity`.
4. `Thing.OwnerClientId` is saved in the world (`ThingSaveData.OwnerSteamId`) - no separate persistence needed.
5. Unowned (`0`) items are open to everyone unless `ClaimOnPickup` is on. A legacy owner that `ResolveOwner` can map to a player counts as owned, so it is never re-claimed by whoever moves it (admin or shared friend).
6. **Most `SetLogic*Message`s are server->client only.** Their `Process` returns early when `GameManager.RunSimulation` is true, so they do nothing on the server and are not patched. The ones that change server state are `SetLogicFromClient` (labeller, hash generator), `SetLogicValueMessage` (rocket motherboard) and `SetLogicReaderMessage` (no side check; not sent by the stock client, guarded against modified clients). Logic devices are otherwise configured through interactions, which `P_Interaction` already guards.
7. **Deny notice.** `NetworkMessages.ServerNoticeMessage` exists but has no client handler in this build, so it would do nothing. Instead the plugin sends a `ChatMessage { HumanId = -1, DisplayName = "Server" }` to the one client via `NetworkServer.SendToClient(msg, NetworkChannel.GeneralTraffic, client)`. That is the message the game's own `say` command broadcasts from a dedicated server; on the client it only prints to chat (no human with id -1, and no re-broadcast because the client is not the server).
8. `InteractExemptTypes` (e.g. `Door`) applies to interactions only. Rename, paint and logic writes use `BlockThingAction`, which ignores it.

## Base zones (`src/BaseZones.cs`)
- Every `Zones.RefreshSeconds` (main thread, `Plugin.Update`) the plugin walks `GridController.AllStructuresPool`, keeps parts whose class (or a base class) is in `Zones.CountTypes`, resolves their owner with `ResolveOwner`, buckets them into `LinkDistance`-sized grid cells per owner and joins neighbouring cells (union-find). Clusters with `>= MinParts` parts become a zone: their bounding box grown by `Radius`.
- There is no roof class in this build; roofs and floors are `Wall` pieces. `Cladding : Structure` is not counted by default.
- `CreateStructureMessage.LocalPosition` and `PlaceCableRunMessage.Origin/End` are `Grid3` in 0.1 m units. `GridController.World.LocalToWorld(g)` gives the world position (the game uses `GridController.World` for every player build).
- A point inside the actor's own zone (or a zone of someone who shares with them) is never blocked, so two bases whose zones overlap can both keep growing.
- Known limits: (1) a player with fewer than `MinParts` parts already inside someone's zone can't extend those builds; fix with a `Shares` entry or `TrustedSteamIds`. (2) Parts are counted per owner, so a base built half-and-half by two friends counts each half separately. (3) A new base gets its zone up to `RefreshSeconds` after reaching `MinParts`. (4) Only placing new structures and cable runs is blocked; existing griefer structures are still covered by the ownership rules.

## Chat commands (`src/ChatCommands.cs`)
- The client sends chat text unchanged (`InventoryManager.OnChatMessage` -> `ChatMessage` to the server); `/` is not special on the client. `P_ChatCommands` (prefix on `ChatMessage.Process`) handles our commands and returns false, so they are not printed or rebroadcast. Unknown `/...` text passes through untouched. SSCM does not hook chat (it takes commands from SSUI over a socket), so there is no clash.
- Sender = `Client.Find(hostId)` (needs SenderPatch). The message's `HumanId` is client-supplied and ignored.
- "Looking at": clients stream their aim point every 50 ms (`Human.PrepareUpdateMessage`: `ChildPosition = AimIk.position`; on the client `AimIkTarget = GetIkTarget()` = camera ray hit within 10 m, else 10 m ahead). On the server it lands in `Human.AimIkTarget` (or `AimIk.position` when `IsOccluded`); the game's own server-side mining uses it. Players: smallest distance from the eye->aim line. Structures: nearest to the aim point when it is a real hit, else first structure along the line.
- Friends are saved in `General.Friends` (setting `.Value` saves the cfg through BepInEx and triggers `Reload`).
- Friend builds: `P_CreateStructure` / `P_PlaceCableRun` set the owner through `BaseZones.BuildOwner`. If the nearest owned structure within `UnclaimLinkDistance` of the build point (cable runs: origin or end) belongs to someone who has the builder as a friend, the new part gets that owner (log `FRIEND build: ...`). Otherwise the builder. Frame upgrades keep the frame's owner (game code), so a friend-built frame finished later stays the host's.
- `/unclaim` floods out from the looked-at structure over the same owner's structures within `UnclaimLinkDistance`, sets `OwnerClientId = 0`, and rebuilds zones. Two-step confirm (30 s).
- `/help` sends `AnnounceMessage` to the one client (what the game's `announce` command uses): the client shows it centre-screen in `ConfirmationPanel` with an OK button, title fixed to "Server Announcement".
- Welcome popup (`src/Welcome.cs`): polls `NetworkBase.Clients` once a second from `Pulse`; 5 s after a client reaches `ClientState.Ready` (its `ClientReady` handshake, sent once the character exists and the world is loaded) it gets the help text plus a `/help` line. "Shown" means sent: the server can't see whether the player clicked OK.
- `/owner`, `/claim` and `/unclaim item` find their target with a server-side raycast from the head towards the aim point (`RaycastThing`), falling back to the nearest-position method. The client sends a point 10 m ahead when the real hit is within ~2.2 m of the player, so up close only the raycast is accurate. `/base` and whole-building `/unclaim` still use nearest position.
- `/public` / `/private` (`src/PublicThings.cs`): structures only, stored in `BepInEx/config/itemprotection.public.txt` as `referenceId owner prefab colourBefore colourPainted` (the save has no field for it); ignored when owner or prefab no longer match. `ForeignOwner` lets everything inside a public structure through, and the structure itself only where the caller passes `publicOk` (button presses except Lock, sorting, putting items in). Tools, rename, paint and logic stay owner-only.
- The public mark is the game's own `CustomName` and paint (both sent with network flag 32 and stored in the save), so no client mod is needed. Machines that already have a custom name are only painted, because IC10 can look devices up by name.
- Releasing a dragged tank or crate sends the same `MoveToWorldMessage` as dropping an item, so `BaseZones.BlockDrop` skips `DraggableThing`; blocking it would leave the player stuck to it. `BaseZones.ReleaseLitter` lets a base owner take what others left there, but skips unowned containers: the game packs a removed player's belongings into an unowned box.
- Items keep their own owner, so `PublicThings.Release` drops it just before an item leaves a public container; otherwise the taker could not put it down again. The taker then owns it. World clicks on a slot take items inside `InteractionMessage` on the server, with no MoveToSlot/Swap message.
- `/claim` is refused when `BaseZones.LocalOwner` says the place is someone else's (nearest owned structure within `Zones.LinkDistance`, else a base zone). Friends count as someone else here.
- `/owner` and `/base` only read. `/base` uses the cluster list from the last zone refresh (`BaseZones.FindCluster`, every cluster incl. ones under MinParts), so counts can lag up to `Zones.RefreshSeconds`. Counts only `Zones.CountTypes` parts (walls/frames), not pipes, cables or machines.

## Item spawning (`src/SpawnGuard.cs`)
- `thing spawn` on a client sends `SpawnDynamicThingMaxStackMessage`; the server's `Process` spawns the item with no admin, `ServerAuthSecret` or creative check (only `serverrun` checks the secret). `SpawnSpawnDataMessage` (creative bundles) and `ThingSpawnMessage` (not sent by the stock client) have the same hole. All three are guarded.
- The server console / SSUI / `serverrun` call `OnServer.SpawnDynamicThingMaxStack` directly, so they are not limited.
- Prefabs are looked up by a hash of the exact name, so the allowed list is compared case-sensitively.

## Doors
- `InteractExemptTypes = Door` covers only `InteractableType.Open` presses (`InteractionMessage` with `InteractWith`) and a crowbar on a finished door (`UseIsShareable`, `ToolIsShareable`). The game itself refuses both when the door is locked; the crowbar also while it is powered.
- `RequestInteractionToServer` and `InteractionMessage` without `InteractWith` set a state directly and skip the lock check. The stock client doesn't send them for doors, so they are owner-only there.
- `AccessChangeFromClient` (access cards) runs on the server and is guarded.

## Terrain (`src/DigGuard.cs`)
- Hand mining arrives as `MineAsteroidMessage`, the voxel tool's dirt as `AsteroidVoxelPaintMessage`. Clients don't change terrain themselves, so a refused dig leaves no fake hole. `AsteroidVoxelMessage` only throws `NotImplementedException` on the server.
- The protected columns are rebuilt with the zones: every structure of the base's owner in or within `LinkDistance` of the base's box, not just `CountTypes` parts.
- Not covered: `Quarry`, `HorizontalQuarry`, `DeepMiner` (they call `VoxelTerrain.SetDensityWorldSpace` directly) and AIMEe, which takes ore without digging.

## Spawn places (`src/SpawnPlace.cs`)
- `Human.CreateCharacter` picks the position from its `StartLocationData`, and the lander/supplies (`ThingSpawnData.Execute`) use `player.StartLocation`, so swapping that argument moves everything. Only its Id hash is saved and sent to clients; a made-up location therefore keeps the original's Id.
- The first saved location per player is kept (`GameManager.AddClientInfo` uses `TryAdd`), so a respawn is checked again from there.
- The Mars list of random starts misspells Donut Flats (`MarsSpawnDonutFlatsDescription`), so the game never sends anyone there by itself; `OtherStart` does find it. On 2026-12-30 the other four starts all had a base within 16 m.
- `Human` is patched on the first frame the world runs, not in `Awake` (see `SpawnPlace.Tick`).

## Day and night length (`src/DayLength.cs`)
- The sun moves by `OrbitalSimulation.TimeScale`. The server puts it in the join data and state updates, so clients follow without a mod. The game's own day length setting can't treat day and night differently.
- Saves hold `SimulationTime` (sun position), not the speed; `OrbitalSimulation.Load` puts the standard speed back, so removing the plugin restores 20-minute days.
- `DayLengthSeconds` is changed too, because plants measure their daily light/darkness needs against it. `CalculateTimeScale` depends on it, hence the correction in `DayLength.Tick`.
- Storm cooldowns count in-game days, so longer days mean fewer storms per real hour. Storm length is in seconds and doesn't change.
- The `orbital timescale` console command is overridden within a second while either multiplier isn't 1.

## Inactive players (`src/Inactive.cs`)
- The game stores no login times. We count minutes away per Steam ID in `BepInEx/config/itemprotection.away.txt`; a missing or damaged entry means 0, an unreadable file turns the feature off until a restart.
- Skipped: online, trusted, base owners, friends of base owners. Nothing happens in the first 10 minutes, after a failed base scan, or when there are no bases at all.
- `/public` structures stay. Structures in someone else's base go to that base's owner; items there, or in others' containers or hands, become unowned. Other players' items are taken out of a container before it is deleted.
- Bodies are destroyed directly, not with `Human.OnEntityDecay` (that would leave a body bag and a box of belongings).
- `InactiveRules` has no game types, so it can be tested outside the game. The deleting itself has only been compiled, not run in a game yet.

## Explosives and tank connectors (`src/ExplosiveGuard.cs`)
- `ItemExplosive` (mining charges, 5.3 m), `Dynamite` (4 m) and `Grenade` (4.3 m) all end in the static `Explosion.Explode(force, pos, radius, ...)`, which gets no source. `P_Explode` finds the explosive standing exactly at `pos` and judges by its owner. A suppressed charge is still used up.
- Dropping one charge off a stack makes a new thing with owner 0, so `P_UseItemUser` + `P_DropExplosive` give it to the player who dropped it. Explosives still unowned fizzle near any owned structure.
- `ExplosiveLinkMessage` is guarded, else a player could link their detonator to someone else's charge.
- Wrenching a tank (`PortableAtmospherics.AttackWith`) attaches it to the connector in its cell on the server without a MoveToSlot message, so `P_Attack` checks the connector's owner (`BlockTankConnect`).
- Not covered: deliberate over-pressure of `DynamicGasCanister` / `GasCanister` (up to 20 m), furnaces, rockets.

## Rockets (`src/RocketGuard.cs`)
- None of the rocket manager's messages check the sender. `AbandonRocketMessage` destroys the whole rocket. `BlockControl` compares the sender with the rocket's owner: the most frequent owner of `RocketNetwork.StructureList` + `Internals`.
- `RocketDataUpLink` steps through a list of every downlink on the server. A link also puts the rocket's devices on the uplink's data network, so logic chips could then write to it, with no message to check. Hence the guard on the `ConnectedDataNetTransmitter` setter plus a sweep every 10 s. The setter is not filtered while the world loads (owners may not resolve yet); the sweep handles those.
- All destinations go through `RocketAvionicsDevice.SetTargetDestination` (map, `DestinationCode` logic). Calls from another thread are queued for the main thread, because owner lookups and chat notices are not thread-safe. The game's own turn-backs call `Rocket.ChangeTarget` directly and are not touched.
- Orbital launch mounts are created by the game without an owner, so everyone can use them.
- Checked against the game code and with rule tests only. Still to try in game with two accounts: uplink stepping, landing on a foreign pad, the cut of an old link.

## Scheduled restart (`src/ScheduledRestart.cs`, `src/RestartClock.cs`)
- AMP's console does not reach the game (`say` and `save` typed there do nothing), so the game calls AMP instead.
- `SaveHelper.AutoSave` returns a `SaveResult`; it is the same save the 5-minute timer makes. Skipped when nobody is online and the game is paused: the game saved when the last player left, and `PrepareToSave` waits for a game tick.
- The call uses `HttpWebRequest` on a worker thread, not `UnityWebRequest`, which refuses plain http in release builds.
- AMP can answer a refusal with status 200 and a `Title`/`Status:false` body, so the body is checked. The real proof is that the game gets stopped (`StopTimeout`).
- `RestartClock.cs` has no game code, so it can be tested outside the game.
- Since 0.17.0 a restart that comes due waits for 5 minutes without players (`RestartClock.Go`), at most `MaxWaitMinutes`, then runs the warnings. The wait length is fixed when the restart comes due; changing any other Restart setting during the wait drops it and plans the next time.
- A player who joins in the seconds between the call to AMP and the stop is still disconnected.
- Works on the live server with nobody online (0.16.0, 2027-01-01). Not seen in game yet: the warnings and the save with players on.

## Not guarded yet (ideas / TODO)
- `SetRecipeMessage`, `FabricatorJobMessage`, `FabricatorJobDeleteMessage`, `DestroyThingRequest` (check which side each runs on first, see finding 6)
- Ownership transfer (`/give`?) and a Launchpad GUI for friends (needs a client mod)
- Handing items over: items keep their owner, so giving someone an item needs a `Shares` entry (or an admin)
- Respecting creative/authoring tools

## Gotchas
- **`BaseUnityPlugin.Update()` never runs on the dedicated server.** Per-frame work (config-file reload, `BaseZones.Tick`) goes through `Plugin.Pulse()`, called from a postfix on `NetworkManager.ManagerUpdate` (`P_Pulse`, main thread, every frame; both callers are time-throttled). Builds before this fix never reloaded the config file and never built zones.
- Server also runs SSCM + the example XML mod; this plugin is independent of both.
- A client can lie about ids inside messages (`SourceId`, `AttackParentId`); only the connection-derived actor is trustworthy.
- Never commit game DLLs, server passwords or SSH keys.
- Test with two accounts. Use `DryRun=true` first on a live world.
