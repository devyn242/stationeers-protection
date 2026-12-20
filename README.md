# Stationeers ItemProtection

Server-side BepInEx 5 plugin for **Stationeers dedicated servers** (StationeersServerUI v5, game build `0.2.6437.27829` beta) that stops players from picking up, moving, using, deconstructing or looting things owned by someone else.

Clients do **not** need the mod - it only runs on the server.

## What it blocks (when the target belongs to another player)
- Picking up / moving / swapping / merging / sorting items, taking items out of another player's inventory or body
- Putting items into someone else's containers
- Interacting with, welding or deconstructing their structures (`Door` exempt by default)

Ownership uses the game's own `Thing.OwnerClientId` (Steam64 ID), which is already saved in the world file.

## Config (`BepInEx/config/com.devyn.stationeers.itemprotection.cfg`, re-read every 60 s)
| Key | Default | Meaning |
|---|---|---|
| `General.Enabled` | true | Master switch |
| `General.DryRun` | false | Log what would be denied, block nothing |
| `General.TrustedSteamIds` | empty | Comma list of admin Steam IDs that bypass everything |
| `General.Shares` | empty | `owner:friend,friend;owner2:friend` |
| `General.FailOpen` | true | Allow when the acting player can't be identified |
| `Rules.ClaimOnPickup` | true | Unowned items become owned by whoever first picks them up |
| `Rules.InteractExemptTypes` | `Door` | Class names anyone may interact with |

Denials are logged as `DENIED ...` in `BepInEx/LogOutput.log`.

## Build
1. Copy these DLLs from the server (`rocketstation_DedicatedServer_Data/Managed/`) and BepInEx (`BepInEx/core/`) into `lib/`:
   `Assembly-CSharp, Assembly-CSharp-firstpass, UnityEngine*, UniTask, Brutal.RakNet, Unity.TextMeshPro, 0Harmony, BepInEx`
2. `dotnet build src/ItemProtection.csproj -c Release -o out`
3. Copy `out/ItemProtection.dll` to `BepInEx/plugins/ItemProtection/` on the server and restart (SSUI + game; no hot reload of DLLs).

See [NOTES.md](NOTES.md) for how it works and what is still TODO.
