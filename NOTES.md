# Engineering notes (read this before changing anything)

## Key findings about Stationeers' networking (build 0.2.6437.27829)
1. **Server code is in `Assembly-CSharp.dll`**, decompiled with `ilspycmd`. Client actions arrive as `ProcessedMessage<T>.Process(long hostId)` on the server (`MoveToSlotMessage`, `SwapSlotsMessage`, `MoveToWorldMessage`, `MergeStackablesMessage`, `UseStackableMessage`, `SortContentsMessage`, `InteractionMessage`, `RequestInteractionToServer`, `AttackWithMessage`, `CreateStructureMessage`, ...). These are our Harmony prefix points.
2. **`hostId` is useless as shipped.** `NetworkManager.ReceiveEvents` calls `HandleGeneralTraffic(_hostId, ...)` and `_hostId` is `-1` on a server. `SenderPatch` is a transpiler that replaces that `ldsfld _hostId` with `ldloc.3` (the RakNet GUID `num3`), which equals `Client.connectionId`. Then `Client.Find(hostId).ClientId` is the sender's real Steam ID. If the transpiler finds no matching call site it logs an error and the plugin falls back to guessing the actor from the items involved (`RootParentHuman`).
3. **Game bug: structure owner is wrong.** `InventoryManager.UsePrimaryComplete` sends `CreatorSteamId = (ulong)ParentBrain.ReferenceId` (e.g. `294`), not a Steam ID. So every player-built structure on an unpatched server has a garbage `OwnerClientId`. Fixes in this plugin:
   - `P_CreateStructure` overwrites `CreatorSteamId` with the verified sender before the game uses it.
   - `ResolveOwner` maps legacy small values back to `Brain.ClientId` via `Thing.Find<Brain>(id)`.
4. `Thing.OwnerClientId` is saved in the world (`ThingSaveData.OwnerSteamId`) - no separate persistence needed.
5. Unowned (`0`) items are open to everyone unless `ClaimOnPickup` is on.

## Not guarded yet (ideas / TODO)
- `SetLogic*Message`, `ThingRenameMessage`, `ThingColorMessage`, `SetRecipeMessage`, `FabricatorJobMessage`, `SetTransferTargetMessage`, `AccessChangeFromClient`, `DestroyThingRequest`
- Chat command or SSCM integration to share/transfer ownership in-game
- Telling the player why an action was denied (e.g. via `ServerNoticeMessage`)
- Respecting creative/authoring tools

## Gotchas
- Server also runs SSCM + the example XML mod; this plugin is independent of both.
- A client can lie about ids inside messages (`SourceId`, `AttackParentId`); only the connection-derived actor is trustworthy.
- Never commit game DLLs, server passwords or SSH keys.
- Test with two accounts. Use `DryRun=true` first on a live world.
