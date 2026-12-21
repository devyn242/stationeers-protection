# Stationeers ItemProtection

Server-side BepInEx 5 plugin for **Stationeers dedicated servers** (StationeersServerUI v5, game build `0.2.6437.27829` beta) that stops players from picking up, moving, using, deconstructing or looting things owned by someone else.

Clients do **not** need the mod - it only runs on the server.

## What it blocks (when the target belongs to another player)
- Picking up / moving / swapping / merging / sorting items, taking items out of another player's inventory or body
- Putting items into someone else's containers
- Interacting with, welding or deconstructing their structures (`Door` exempt by default)
- Renaming (labeller), repainting (spray can) and writing logic values (labeller, hash generator, rocket computer) to their items/structures. `InteractExemptTypes` does **not** apply to these, so anyone can open a shared door but not rename, repaint or change its logic settings.

- **Building near someone else's base.** A base is a cluster of at least 20 walls/frames (roofs and floors are wall pieces) owned by one player. Nobody else may build or lay cable-gun runs within 250 m of it. Smaller clusters get no zone, so a griefer can't claim land by dropping a few frames.

Ownership uses the game's own `Thing.OwnerClientId` (Steam64 ID), which is already saved in the world file. The plugin also fixes the owner the game records for new structures and cable-gun cable runs (see NOTES.md).

## Config (`BepInEx/config/com.devyn.stationeers.itemprotection.cfg`, re-read every 60 s)
| Key | Default | Meaning |
|---|---|---|
| `General.Enabled` | true | Master switch |
| `General.DryRun` | false | Log what would be denied, block nothing |
| `General.TrustedSteamIds` | empty | Comma list of admin Steam IDs that bypass everything |
| `General.Shares` | empty | `owner:friend,friend;owner2:friend` |
| `General.LegacyOwners` | empty | `oldBrainId:steamId,...` for structures whose owner is an old brain id that no longer resolves (player has respawned since) |
| `General.FailOpen` | true | Allow when the acting player can't be identified |
| `General.NotifyPlayer` | true | Send the denied player a private `Server:` chat line (max one per 3 s; never in DryRun) |
| `General.NotifyText` | `That belongs to another player.` | Text of that chat line |
| `Rules.ClaimOnPickup` | true | Unowned items become owned by whoever first picks them up |
| `Rules.InteractExemptTypes` | `Door` | Class names anyone may interact with |

| `Zones.Enabled` | true | Base protection zones on/off |
| `Zones.Radius` | 250 | Metres around a base's outermost parts where only the owner (and their `Shares` friends) may build |
| `Zones.MinParts` | 20 | Parts one player needs in one cluster for it to count as a base |
| `Zones.CountTypes` | `Wall,Frame` | Class names that count as building parts |
| `Zones.LinkDistance` | 10 | Parts about this close belong to the same base |
| `Zones.RefreshSeconds` | 30 | How often the base list is rebuilt |
| `Zones.NotifyText` | `You can't build this close to another player's base.` | Deny notice for zone blocks |

Denials are logged as `DENIED ...` (or `[DRY-RUN] would deny ...`) in `BepInEx/LogOutput.log`. Repeated entries for a `Shares` owner are merged (`a:b;a:c` = `a:b,c`).

## Build
1. Copy these DLLs from the server (`rocketstation_DedicatedServer_Data/Managed/`) and BepInEx (`BepInEx/core/`) into `lib/`:
   `Assembly-CSharp, Assembly-CSharp-firstpass, UnityEngine*, UniTask, Brutal.RakNet, Unity.TextMeshPro, 0Harmony, BepInEx`
2. `dotnet build src/ItemProtection.csproj -c Release -o out`
3. Copy `out/ItemProtection.dll` to `BepInEx/plugins/ItemProtection/` on the server and restart (SSUI + game; no hot reload of DLLs).

See [NOTES.md](NOTES.md) for how it works and what is still TODO.
