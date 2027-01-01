# Stationeers ItemProtection

Server-side BepInEx 5 plugin for **Stationeers dedicated servers** (StationeersServerUI v5, game build `0.2.6437.27829` beta) that stops players from picking up, moving, using, deconstructing or looting things owned by someone else.

Clients do **not** need the mod - it only runs on the server.

## What it blocks (when the target belongs to another player)
- Picking up / moving / swapping / merging / sorting items, taking items out of another player's inventory or body
- Putting items into someone else's containers
- Interacting with, welding or deconstructing their structures (by default anyone may open and close doors, see below)
- Renaming (labeller), repainting (spray can) and writing logic values (labeller, hash generator, rocket computer) to their items/structures. `InteractExemptTypes` does **not** apply to these, so anyone can open a shared door but not rename, repaint or change its logic settings.

- **Doors are usable by everyone but only the owner (and friends) can change them.** Anyone can press open/close, or force an unpowered door with a crowbar. Nobody else can dismantle a door, switch it off, lock or unlock it, or change which access cards open it. So to keep people out, players build their own lock: lock the door with logic, require an access card, or weld a manual hatch shut. A door run by an airlock controller still cycles for anyone who presses it, unless it needs an access card.

- **Building near someone else's base.** A base is a cluster of at least 20 walls/frames (roofs and floors are wall pieces) owned by one player. Nobody else may build or lay cable-gun runs within 250 m of it. Smaller clusters get no zone, so a griefer can't claim land by dropping a few frames.
- **Dropping things in someone else's base.** Other players can't drop, throw or place loose items inside a protected base or within 50 m of it (`Zones.NoDropRadius`). Friends can, and letting go of a dragged tank or crate always works.
- **Digging near someone else's base.** Other players can't dig, or place dirt with the voxel tool, within 25 m of any structure of a protected base (`Zones.DigRadius`). The area is a square around each part, not a circle, and covers every height down to bedrock, so nobody can tunnel under a base. Charges whose blast would reach that ground fizzle. Friends can dig. Mining machines and AIMEe robots are not covered (machines can't be built within 250 m of someone else's base anyway).
- **Things left behind.** A base owner may pick up loose items other players left lying in or right beside (about 10 m) their protected base (`Zones.OwnerPickup`). They become the base owner's. Things being carried or stored in a container stay protected.

- **Spawning in someone else's base.** If a player's start location is in another player's base zone (250 m), they are placed elsewhere, together with their lander and supplies. New players get another free start location of the world, or the nearest free flat ground if all are taken. Respawning players land beside their own base, or near where they would have spawned if they have none. Being closer to your own (or a friend's) building than to the other base is fine, and an assigned spawn point is always used (`Spawning.AwayFromBases`).

- **Connecting a tank to someone else's connector** (a loose tank wrenched onto their Portables Connector could drain their pipes).
- **Blowing up someone else's buildings.** Mining charges, dynamite and grenades fizzle if another player's structure is within the blast plus 10 m. This does not protect your base from your own charges, or from friends you added. Over-pressured tanks are not covered.

- **Taking over someone else's rocket or launch pad.**
  - A rocket belongs to whoever owns most of its parts. Only they and their friends can link a data uplink to it, set its destination or mode, change auto-land, or abandon it. Links to other players' rockets, including ones made earlier, are cut within about 10 seconds. The uplink's screwdriver button skips rockets you can't use.
  - Rockets can only be sent to pads of their owner or a friend, pads nobody owns (such as orbital pads), and pads shared with `/public`. This also covers logic chips. A rocket already on its way still lands.
  - Not covered: damage from a crashing or exploding rocket, building a rocket on a pad outside a protected base, and docked umbilicals pairing up by themselves. A pad owner can't remove a visitor's rocket from their public pad.

- **Spawning items for free.** The game lets any player type `thing spawn <item>` in the F3 console. Players can only spawn basic tools (`Spawning.AllowedItems`), 10 per hour, so someone who is stuck can still get a crowbar. Admins in `Spawning.AdminSteamIds` can spawn anything.

## Chat commands (no client mod needed)
| Command | What it does |
|---|---|
| `/friends` | List your friends |
| `/addfriend` | Add the player you are looking at (within ~10 m). `/addfriend <name>` adds an online player by name |
| `/removefriend` | Remove the player you are looking at, or `/removefriend <name>` / `<#number from /friends>` / `<Steam ID>` |
| `/unclaim` | Look at your building, type `/unclaim`, then `/unclaim confirm` within 30 s. Releases the whole connected building (only your parts) so it belongs to nobody |
| `/public` | Look at your locker or machine: everyone can open it, use it, and take or put things in it, but only you and your friends can dismantle it or change its settings or lock. What's inside is free for anyone to take. It is marked for everyone to see: "PUBLIC - " in front of its name, and painted green (`Commands.PublicRename`, `Commands.PublicColor`). Not for doors (already usable by all) or tank connectors |
| `/private` | Stop sharing it: the name and colour go back to what they were. Everything still inside is yours to take |
| `/unclaim item` | Releases only the structure or loose item you look at, so anyone can use **and dismantle** it. Your own things inside it stay yours. `/claim` undoes it |
| `/claim` | Take ownership of the unowned structure or loose item you look at. Doesn't work at someone else's base |
| `/help` | Shows the command list in a centre-screen popup (the game's "Server Announcement" box), with the Discord invite. Each player also gets it once automatically, the first time they join |
| `/owner` | Look at a structure or loose item: tells you who owns it, and whether you're friends |
| `/base` | Look at a building: shows how many walls/frames/roofs it has and whether it's protected yet (`Zones.MinParts`). Looking at nothing: tells you whether you're standing in someone's base zone and can build there |

Friends are one-way: adding someone lets them use your things and build in your base zone, not the other way round. Anything a friend attaches to your building (nearest owned part within 3 m is yours) becomes yours, so you can still remove it (`Rules.FriendBuildsToOwner`). Commands are private: other players don't see them, and replies come as a private `Server:` line.

Ownership uses the game's own `Thing.OwnerClientId` (Steam64 ID), which is already saved in the world file. The plugin also fixes the owner the game records for new structures and cable-gun cable runs (see NOTES.md).

## Config (`BepInEx/config/com.devyn.stationeers.itemprotection.cfg`, re-read every 60 s)
| Key | Default | Meaning |
|---|---|---|
| `General.Enabled` | true | Master switch |
| `General.DryRun` | false | Log what would be denied, block nothing |
| `General.TrustedSteamIds` | empty | Comma list of admin Steam IDs that bypass everything |
| `General.Shares` | empty | `owner:friend,friend;owner2:friend` |
| `General.Friends` | empty | Written by `/addfriend` / `/removefriend` (same format as Shares, merged with it). Safe to edit by hand |
| `Rules.FriendBuildsToOwner` | true | Parts a friend attaches to your building become yours |
| `Commands.Enabled` | true | Chat commands on/off |
| `Commands.WelcomePopup` | true | Show each player the help popup once. Players already shown are listed in `BepInEx/config/itemprotection.welcomed.txt` (delete a line and restart to show it again) |
| `Commands.DiscordInvite` | `https://discord.gg/Xuk3mPzSjv` | Invite shown in both popups; empty = no Discord line |
| `Commands.UnclaimLinkDistance` | 3 | `/unclaim` follows parts within this many metres of each other |
| `General.LegacyOwners` | empty | `oldBrainId:steamId,...` for structures whose owner is an old brain id that no longer resolves (player has respawned since) |
| `General.FailOpen` | true | Allow when the acting player can't be identified |
| `General.NotifyPlayer` | true | Send the denied player a private `Server:` chat line (max one per 3 s; never in DryRun) |
| `General.NotifyText` | `That belongs to another player.` | Text of that chat line |
| `Rules.ClaimOnPickup` | true | Unowned items become owned by whoever first picks them up |
| `Rules.InteractExemptTypes` | `Door` | Class names anyone may use (buttons; for doors open/close and crowbar). Never allows dismantling |

| `Zones.Enabled` | true | Base protection zones on/off |
| `Zones.Radius` | 250 | Metres around a base's outermost parts where only the owner (and their `Shares` friends) may build |
| `Zones.MinParts` | 20 | Parts one player needs in one cluster for it to count as a base |
| `Zones.CountTypes` | `Wall,Frame` | Class names that count as building parts |
| `Zones.LinkDistance` | 10 | Parts about this close belong to the same base |
| `Zones.RefreshSeconds` | 30 | How often the base list is rebuilt |
| `Zones.NotifyText` | `You can't build this close to another player's base.` | Deny notice for zone blocks |
| `Zones.NoDropRadius` | 50 | Metres around a base where others can't drop loose items. 0 = off |
| `Zones.NoDropNotifyText` | `You can't drop things in or near another player's base.` | Deny notice for that |
| `Zones.DigRadius` | 25 | Metres around each part of a base (square, down to bedrock) where others can't dig or fill terrain. 0 = off |
| `Zones.DigNotifyText` | `You can't dig this close to another player's base.` | Deny notice for that |
| `Zones.OwnerPickup` | true | Base owners may take loose items others left in their base |
| `Spawning.Enabled` | true | Limit what players can spawn with `thing spawn` |
| `Spawning.AdminSteamIds` | empty | Steam IDs that may spawn anything (no other bypass; `TrustedSteamIds` may too) |
| `Spawning.AllowedItems` | basic tools | Exact item names everyone may spawn: `ItemCrowbar,ItemWrench,ItemScrewdriver,ItemWireCutters,ItemDrill,ItemAngleGrinder,ItemWeldingTorch,ItemPickaxe,ItemFlashlight,ItemDuctTape` |
| `Spawning.ItemsPerHour` | 10 | Allowed items per player per hour |
| `Spawning.AwayFromBases` | true | Players whose start location is in someone else's base zone spawn somewhere free, with their lander and supplies |
| `Time.DayMultiplier` | 2 | How many times longer daylight lasts than normal (about 10 minutes). 1 = normal. Applies within a minute, no restart |
| `Time.NightMultiplier` | 1.5 | The same for the night |
| `Inactive.Mode` | List | Players with no protected base who have not joined for `Inactive.Hours`. `Off` = ignore. `List` = only write in the log who would be removed. `Remove` = delete their body, items and structures for good (the newest save is copied to `removed-players-backups` first) |
| `Inactive.Hours` | 48 | Hours without joining. Only time the server is running counts, starting when this version is first installed |
| `Inactive.KeepFriends` | true | Never remove a friend (`/addfriend`) of someone with a protected base |
| `Inactive.MaxThings` | 300 | Someone who owns more than this is only listed, never removed |
| `Rockets.ProtectControls` | true | Only a rocket's owner and friends can link to it, fly it or abandon it |
| `Rockets.ProtectPads` | true | Rockets can only go to their owner's, a friend's, unowned or `/public` launch pads |
| `Restart.Enabled` | false | Scheduled restarts through AMP, see [below](#scheduled-restarts-amp) |
| `Restart.Times` | `10:00,22:00` | Times of day, 24-hour clock |
| `Restart.MaxWaitMinutes` | 60 | With players online at the set time, wait up to this long for an empty server, then warn them and restart anyway. 0 = start the warnings at the set time |
| `Restart.UtcOffset` | 10 | Hours the clock used in `Times` is ahead of UTC (10 = Brisbane) |
| `Restart.AmpUrl` | `http://127.0.0.1:8083/API/WebhookPlugin/TriggerWebhookEvent` | AMP's webhook address. Must be https unless it is on the same machine |
| `Restart.AmpToken` | empty | Secret bearer token from AMP's webhook settings. Never commit or share it |
| `Explosives.Enabled` | true | Mining charges, dynamite and grenades fizzle near other players' structures |
| `Explosives.SafeMargin` | 10 | Extra metres beyond the blast radius that must be free of other players' structures |

Denials are logged as `DENIED ...` (or `[DRY-RUN] would deny ...`) in `BepInEx/LogOutput.log`. Repeated entries for a `Shares` owner are merged (`a:b;a:c` = `a:b,c`).

## Scheduled restarts (AMP)
At `Restart.Times` the mod restarts the server if nobody has been online for 5 minutes. Otherwise it waits without a message, and restarts as soon as the server has been empty for 5 minutes. If players are still on after `Restart.MaxWaitMinutes` (60), it warns them in chat (10 min, 5 min, 1 min, 10 s) and restarts anyway, so 70 minutes after the set time at the latest.

For the restart it saves (not needed when the game is paused and empty), checks that the save worked and then calls AMP's webhook. If the save fails, AMP refuses or AMP doesn't stop the game within 3 minutes, the restart is called off, players are told and the reason is in the log. A server that started less than 30 minutes ago skips its turn.

In AMP (Professional or higher), on the instance:
1. Configuration: make a webhook bearer token and paste it in `Restart.AmpToken` on the server.
2. Schedule: add the event trigger "Webhook Event Received" with these tasks in this order: Stop the application; Wait for state Stopped (120 s); Update the application; Wait for state Updating (60 s); Wait for state Stopped (1800 s); Take a backup (Dirty Only off, or it is skipped when AMP saw nobody join); Wait 60 seconds; Start the application. AMP does not wait for an update to finish by itself: starting the game too early makes AMP lose track of it.
3. Set `Restart.Enabled = true`. When a full restart has worked, switch off any other restart trigger.

## Build
1. Copy these DLLs from the server (`rocketstation_DedicatedServer_Data/Managed/`) and BepInEx (`BepInEx/core/`) into `lib/`:
   `Assembly-CSharp, Assembly-CSharp-firstpass, UnityEngine*, UniTask, Brutal.RakNet, Unity.TextMeshPro, 0Harmony, BepInEx`
2. `dotnet build src/ItemProtection.csproj -c Release -o out`
3. Copy `out/ItemProtection.dll` to `BepInEx/plugins/ItemProtection/` on the server and restart (SSUI + game; no hot reload of DLLs).

See [NOTES.md](NOTES.md) for how it works and what is still TODO.
