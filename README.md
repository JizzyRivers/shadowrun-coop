# shadowrun-coop

p2p co-op for shadowrun returns / dragonfall / hong kong. two people, two copies of the game, one run. host/join over tcp, no server, no steam lobby nonsense.

built on hong kong (the newest engine) and it loads the returns and dragonfall campaigns into it as imports, so one client plays all of them. lowkey the whole thing is a lockstep sim bolted onto a unity 4 turn based game that was never meant to know a second player exists, so some of it is cursed

## what works rn (all tested with two windows on one pc)

- host / join, version handshake, ping, F10 panel in game
- two runners: you each bring ur own character, the guest sees the hosts and vice versa. host owns the first runner, guest owns the second
- moves, turn ends, abilities, shooting: ur clicks get sent and replayed on the other side, rng is reseeded per command so dice rolls match (same hit chance, same dice roll, same damage). attacks never overlap: if host and guest click a shot at the same moment, one waits for the other to finish resolving (a shot draws its dice seconds after the click, two at once rolled in a different order on each side). host ai also waits for the guests shot
- enemy ai runs on the host only. the guest silences its own ai and replays what the host ai does (moves, attacks, end turn). this is what fixed the desyncs
- talking / doors / pickups: interactions replay, conversations have one side in control (host, or whoever started it) and the other sides clicks are ignored, popups press the same button on both
- multi player dialogue: with 2+ runners in the scene every `$(l.name)` becomes both street names ("rook and vex"), he/she/his/him become they/their/them with the verb fixed ("they look", "they're"), guy/man/sir become chummers. text rewrite lives in `src/MultiText.cs` (pure string code, has its own tests)
- conversation checks: an option is available if ANY runner in the party meets its conditions, so whoever has the charisma/skill carries the whole table
- state hashes every 2 s, logged as `SYNC OK` or `DESYNC` with both dumps so u can see exactly what drifted
- campaign imports: seattle, berlin, dragonfall extended, dead mans switch (the full returns version) all show up as story campaigns in hong kong

## what doesnt / untested

- the guests runner on the hosts screen is the real character but the guests PlayerZero is still ur own runner, so script stuff that talks about "the main character" is wrong on one side
- scene changes: both machines now load the new scene and the runners get re placed (tested host triggered load of a second scene, ends in `SYNC OK`). only tested with the forced load test, not by walking into a real transition region yet. needs the fresh install (the patcher now keeps the next scene path per process, two copies on one pc used to fight over it in playerprefs)
- item popup inventory drags, skill check dice inside conversations: not tested
- enemy ap is not mirrored on the guest, scripted (non ai) npc movement still runs on both sides
- tested in a few scenes with a few enemies for a few turns, not a whole mission
- dialogue rewrite only knows the common tokens (name, he, his, him, hisher, guy, man, sir, honorific). race / sex tokens are left as the game writes them, and a few lines read a bit odd ("chummers walks in"). the any-player check is tested with different stats (decking, etiquette, strength / charisma / intelligence / quickness, in a real scene with either side starting the talk). one btl guy intelligence option reads a different player than the rest and isnt covered
- no save sharing, no mid campaign join
- dragonfall has a trigger op (`Set Hack Status On Matrix Node Object`) that hong kong doesnt have, some missing audio bundles

## quick start (the launcher)

no powershell, no command line. grab `ShadowrunCoopLauncher.exe` from the [releases](https://github.com/JizzyRivers/shadowrun-coop/releases) page, double click it. u need a steam copy of shadowrun hong kong, thats it (the exe carries its own .net)

1. **find the game**: it looks through ur steam libraries by itself. if it doesnt find it hit browse and pick the folder with `SRHK.exe`
2. **install the mod**: one button. backs up the original files first (`.orig`), has a remove button that puts everything back exactly. both players do this once
3. **host or join**: pick a name, pick host or join. host sends the friend the address + port from the dropdown (copy invite button). friend picks join, types it in. hit launch game. windows firewall asks the first time, press allow
4. in game both of u pick the same campaign + ur own runner like normal, host goes first

testing alone with two windows? tick the "two copies on this one pc" box and launch twice (that box is the single instance patch, see below)

## playing over the internet

the game talks plain tcp on one port (27055 by default). only the host has to be reachable, the friend just connects out. two ways:

**easy way, a free vpn app (no router stuff)**
- both of u install the same virtual lan app, tailscale / zerotier / radmin vpn all work
- join the same network in it. each pc gets a private address (like `100.x.x.x`)
- host picks "i host" in the launcher, tells the friend their vpn address. friend picks "i join a friend", types it, launch

**router way, port forwarding**
- on the hosts router forward tcp port 27055 to the hosts pc (the launcher shows ur pcs local address in the dropdown, the one that looks like `192.168.x.x`)
- friend joins using the hosts public ip (google "what is my ip") and port 27055
- if ur isp shares one public address between customers (cgnat) forwarding cant work, use the vpn way

**either way**
- there is no password or encryption. anyone who can reach the hosts port while its waiting can join. only host when ur about to play, only give the address to friends
- same game version + mod installed + same campaign on both sides, host launches first
- same house / same wifi? skip all of it, use the address from the dropdown
- doesnt connect? check address + port, check the host launched first, and read `coop.log` in `SRHK_Data` on both pcs (the launcher has a button for the folder). a wrong version shows up as a rejected connection there

## how it works

one dll (`CoopMod.dll`, compiled against the games own mono assemblies) and a mono.cecil patcher that puts a handful of IL calls into `Assembly-CSharp.dll`. the patcher always starts from the pristine `.orig` so re-running is safe.

- **loader**: hook in `MainMenuScene.Awake` creates the coop object
- **commands**: hook in `CommandRecorder.Add` (the game already records moves/abilities/end turn for its own replays), plus ability hooks for the rich args. only user initiated stuff crosses the wire, checked with a call stack whitelist
- **ownership**: veto at the top of `WalkPath`, `BuildPathToTile`, `AdvancePlayer`, `ActivateAbility` so u cant drive the other players runner
- **rng**: gameplay `UnityEngine.Random` calls in the combat/ai classes are redirected to a seeded xorshift, reseeded from the command id. visual code keeps real unity random
- **host ai**: `GumboAgent.AgentUpdate` and `PlayerAI.StartRain` are vetoed on the guest, the host forwards `NMOV` / `AAT` / `NEND`
- **dialogue text / checks**: `Utilities.TextExpansion` gets its text run through `MultiText` first, `ConversationManager.EvaluateLink` is wrapped so every runner is tried in turn
- **dialogue / popups**: guards on `Interact`, `SelectResponse`, `Continue`, `InputSubmit`, `InputBack`, and both popup `OnClickMessage`s

full message list is in [docs/PROTOCOL.md](docs/PROTOCOL.md).

## build

needs a copy of hong kong (steam), the .net sdk (net10), powershell. (u only need this to build from source, players just use the launcher)

```powershell
.\build.ps1                      # compile src\*.cs -> out\CoopMod.dll, patch + deploy into the game
.\build.ps1 -Game "<path to SRHK_Data\Managed>"   # if ur install isnt on D:
.\build.ps1 -NoDeploy            # compile only
.\build.ps1 -NoDeploy -Launcher  # also builds out\launcher\ShadowrunCoopLauncher.exe (single file, ~50 mb because it carries .net)
```

paths in the scripts default to `D:\Games\Shadowrun Hong Kong\...`, edit them for ur machine. every file the patcher touches gets a `.orig` backup next to it first.

### two copies on one pc

unity refuses to run the same exe twice ("player is already running"). `tools\patch_single_instance.py` flips that one check in `SRHK.exe` (backup kept as `SRHK.exe.orig`). its unitys own instance lock, nothing to do with steam drm and it doesnt touch that. on two different pcs u dont need it.

### importing the other campaigns

`tools\copy_missing_bundles.py` copies the asset bundles hong kong is missing from ur dragonfall / returns installs (additive, never overwrites, has `--undo`). the content packs themselves go in `%LOCALAPPDATA%\Harebrained Schemes\Shadowrun Hong Kong\ContentPacks`.

## run it

```
SRHK.exe -coop-host 27055                      # host
SRHK.exe -coop-join 127.0.0.1 27055            # guest
```

or hit F10 in game for the host/join panel. F9 dumps the campaign list. other flags: `-coop-name`, `-coop-shared` (turn the ownership veto off), `-coop-launch dms|df|hk` (skip menus), `-coop-startscene`, `-coop-gun`, `-coop-combat`, `-coop-convo`, `-coop-testmove` (test drivers).

## tests

there are no unit tests, the tests are two game windows doing things by themselves and a log that says `SYNC OK`:

| script | what it does |
|---|---|
| `test-launch.ps1` | one instance, starts a campaign and screenshots it |
| `test-sync.ps1` | host walks around, guest tries to move the hosts runner (must be blocked), hashes must match |
| `test-combat.ps1` | enemy scene, both players shoot, host ai fights back |
| `dotnet run --project tests/multitext` | the dialogue rewriter on its own, no game needed |
| `test-convo.ps1` | popup then a conversation the host starts, guest click must be blocked |
| `test-convo-guest.ps1` | same but the guests runner starts it and drives, now the host click must be blocked |
| `test-skill.ps1` | gives the two runners different decking / etiquette levels and checks the any-player check on 17 real convos: decking, etiquette and strength / charisma / intelligence / quickness gates (about 350 checks, 2 wrong, one odd option) |
| `test-skill-real.ps1` | real scene (barrens lonestar guard): only the guests runner has etiquette security, host talks, the gated option still shows up and plays out on both |
| `test-skill-real-guest.ps1` | same but the guest starts the talk and only the hosts runner has the skill |
| `test-transition.ps1` | host loads a second scene mid session, both machines have to load it and agree afterwards |

keep ur hands off the windows while they run, clicking in them pollutes the test. logs land in `SRHK_Data\coop.log` (both instances write to it, lines are tagged with the pid).

## legal-ish

this repo has no game files, no assets, no binaries. u need ur own copies of the games. unofficial fan project, not affiliated with harebrained schemes / paradox. MIT licensed (see LICENSE).
