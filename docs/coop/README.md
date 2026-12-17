# LunaCoop

LunaCoop is a fork of Luna Multiplayer (LMP) for playing Kerbal Space Program together **as a crew**. Both players
share one clock and see the same ship. One player flies it while the other watches the real controls. The controls
can be handed back and forth mid-flight.

## What it changes compared to LMP

| | LMP | LunaCoop |
|---|---|---|
| Time | Each player in their own "subspace" | One shared clock; warping is a request everyone follows |
| Other player's ship | Position updates, visible jumps | Smooth replay at 25 Hz, predicted to the present (centimetre-level at 100–250 ms ping) |
| Engines, throttle, SAS | Mostly invisible | Engine flames, throttle, SAS/RCS and staging shown live on the copilot's own gauges |
| Flying together | Spectate only | **Take control** / **Hand controls to copilot** mid-flight, no visible jump; **Join** another player's ship |
| Different ships | Yes | Yes: each player simulates the vessel they control and replays the other's (e.g. one flies the booster back while the other flies the upper stage) |
| Tunnels and odd networks | A path that drops large packets (some tunnels do) silently stops your ship uploads: others see your status but never your ship | Packets start at 576 bytes and grow only as far as they get through (up to the MTU setting); big unreliable updates are split instead of sent as one oversized packet; if your uploads still get stuck, the co-op window says so in red |

There is a single simulator per vessel: whoever holds the controls runs its physics, and everyone else replays it.
Two physics engines never disagree about the same ship.

## Install

Both players need the LunaCoop client. The host also needs the LunaCoop server. The client does not work with a
stock LMP server, and the stock LMP client does not work with a LunaCoop server.

### Client (each player, macOS or Windows)

1. Close KSP and back up `GameData/LunaMultiplayer` if you have stock LMP installed.
2. Unzip `LunaCoop-GameData.zip`. Copy its `GameData/LunaMultiplayer` and `GameData/000_Harmony` folders into
   KSP's `GameData` folder, replacing the old ones. On macOS that is
   `~/Library/Application Support/Steam/steamapps/common/Kerbal Space Program/GameData`.
3. Your LMP settings (player name, server list) live in `GameData/LunaMultiplayer/Data` and are kept.

### Server (host)

Requires the .NET 10 runtime.

1. Unzip `LunaCoop-Server.zip` somewhere, e.g. `~/LunaCoopServer`.
2. To keep your current world, stop the old server, back it up, then copy its `Universe` folder and `Config` folder
   into the new server folder.
3. In `Config/WarpSettings.xml`, set `<WarpMode>Shared</WarpMode>` (the default for new configs).
4. Start it: `cd ~/LunaCoopServer && dotnet Server.dll` (stop with Ctrl+C so it saves).

Port forwarding and playit.gg work exactly as with LMP (UDP, default port 8800).

## Playing

First session: [playtest.md](playtest.md) is an hour-long checklist that covers everything below.

The **LunaCoop** window opens by itself once you join a co-op server and takes the place of Luna Multiplayer's own
window. It sits at the top right; drag it anywhere. The toolbar button (or the window's close button) hides and shows
it, and the **-** button folds it down to the essentials. It shows only what matters where you are:

| Where | What the window shows |
|---|---|
| Flight | shared time, your ship and who flies it (Take control / Hand controls), the players elsewhere, saves and Revert, the link |
| VAB / SPH | who builds with you and the assemblies, the players elsewhere; the clock only while someone warps, no saves |
| Space Center, Tracking Station | shared time, the players (Join), saves, the link |

The bottom row has **Chat**, **Settings** and **Disconnect**. **LMP** brings back Luna Multiplayer's own window for
the craft library, screenshots and the admin tools.

- **Shared time** (top line) shows the shared clock and who is warping. Any player can warp, and everyone follows.
  Warp is held at 1x while any player's ship is under thrust or in atmosphere, and the window says why.
  **Stop warp** stops it for everyone.
- **Who is flying:** in flight, a coloured banner under the ship's name says who has the controls: green
  "You are flying", blue "Anita is flying" when you are copilot.
  - As copilot you see the pilot's ship exactly as they fly it, and their throttle, SAS, RCS, staging and engine
    flames show on your own KSP gauges.
  - **Take control** takes over. The handover is instant, and the ship keeps flying with no jump.
  - **Hand controls to copilot** gives them back to whoever is watching.
- **Players** (in flight and in the VAB/SPH, **Elsewhere**) lists everyone who isn't with you: what they are doing,
  which ship they fly and how far away it is. **Join** switches you to that ship as copilot.
- **Different ships:** after staging, the copilot can switch to the separated stage and press **Take control**.
  From then on each game flies its own vessel and shows the other one live.
- **Launch site:** you see the other player's rocket or kerbal at the pad (LMP hid them inside its safety bubble).
  You can't launch onto a pad their vessel occupies; you get a message instead.
- **Saves** are shared: the whole world (every ship, kerbal and the shared clock) is saved on the server.
  - **F5** or **Quicksave** saves for everyone. **Alt+F5** makes a named save.
  - Every launch is saved automatically, so **Revert to Launch** (pause menu or the window's **Revert**) works
    for the pilot and the copilot alike.
  - **Revert to VAB/SPH** (pause menu) also goes back to the launch, but with the ship taken off the pad and its
    crew free again; whoever built it lands in the editor with the craft loaded, and everyone else at the
    Space Center.
  - **F9**, **Revert** or **Load** in the saves list (**all N**) asks the other players first: they get a "Go back
    in time?" prompt (on top of everything, mid-screen) showing how much game time would be lost. If anyone declines (or nobody answers within a
    minute), nothing happens.
  - When everyone agrees, the world and the clock go back. Both games show a "Going back to ..." loading screen,
    reconnect by themselves and return to the ship they were on: the pilot at the controls, the copilot aboard.
    This takes about 15 seconds.
- **Link** (bottom line) shows your ping and how much smoothing is applied; **more** shows how far behind each
  replayed ship is drawn and how it is projected to the present.

## Building together

The VAB and the SPH each hold **one shared build** on the server. Whoever walks in sees it, and every change either
player makes shows up on the other's screen within a moment: parts added, moved, removed, symmetry, fuel and
part settings, staging, the craft's name, and who sits where.

- **Walk in together.** The first player to enter an empty VAB shares whatever craft their editor opened with.
  Later arrivals get the shared build instead of their own (save your craft first if you want to keep it).
  The LunaCoop window says "Building with Anita".
- **Pick up, put down.** A part (or a stack) in your hand is yours until you put it down: the other player sees it
  as an amber see-through copy with your name, following your mouse, and can't grab it or attach to it.
- **Several assemblies.** Drop a part in empty space, as in stock KSP, to start another assembly next to the craft,
  e.g. an upper stage while your friend works on the booster. The LunaCoop window lists the assemblies; press
  **Work on** to make one your craft for editing (staging, symmetry, the part list's numbers then apply to it).
  To join two, work on one, pick up the other and attach it as you would any part.
  Each assembly has its own name: the name box shows the one you work on, and renaming it renames only that one
  (an unnamed assembly is called after its top part, e.g. "Mk1 Command Pod").
- **Undo** (Ctrl+Z) steps back through what you have seen, your friend's changes included, and sends the result
  to them. **Work on** starts a fresh undo history.
- **Load** puts a saved craft into the shared build in place of the assembly you work on; **New** clears it.
  The other assemblies stay. **Save** saves your craft to your own craft list.
- **Crew** is shared too: the kerbals in each pod are the same in both games (crew tab, mass, Δv), and whoever
  presses Launch flies with them. A pod you add gets its crew from your game; your friend can change it.
- **Launch** launches the assembly you work on. The build stays as it was for the next launch.
- **Revert to VAB** brings you back to the shared build working on the rocket you launched: if it came from the
  build, you are back on that assembly (with any changes your friend made meanwhile); if it didn't, it joins the
  build as an assembly of its own. Your friend's craft stays as it is either way.
- The build is kept on the server (`Universe/CoopEditor`), so it is still there tomorrow.
- **Rough edges.** Undoing an attach removes the attached parts, as in stock (Redo brings them back). While you hold
  a part, your friend's changes to it wait until you put it down. The VAB and the SPH have both had the full two-game test.

## How it works (short)

- Pilot sends 25 snapshots/s of the vessel in the body-fixed frame (unreliable UDP; newest wins).
- Copilot buffers them, interpolates (Hermite, velocities taken from the path), and plays them back slightly behind
  real time. The delay adapts to the measured jitter, and the result is projected forward to the present using the
  path's velocity and acceleration. Physics rigidbodies are moved too, so collisions and the camera behave.
- Cockpit state (throttle, stick, SAS, engines on/off) is sent on change and 4×/s otherwise. It is applied to the
  replica, so its engines show flames and it reacts as the pilot's ship does.
- Handover: the new pilot continues from the state it was already showing (centimetre-accurate). The old pilot
  switches to replaying it from its own recent history, so neither side sees a jump.

## Measured (two KSP copies on one Mac, network simulated by the server)

| Network | Replica error (mean / p99) | Handover step | Smoothness vs local physics (p95 accel) |
|---|---|---|---|
| none | 3–4 cm / 15–30 cm | 1–2 cm | — |
| 60–100 ms one-way, 1% loss | 1–5 cm / 15–60 cm | 0–1 cm | 14 vs 11 m/s² |
| 150–250 ms, 3% loss | 1–5 cm / 10–50 cm | 1–4 cm | 19 vs 12 m/s² |

Measured on a rocket under full thrust at 150–400 m/s. Other cases at 60–100 ms, 1% loss:

| Case | Replica error (mean / p99) | Handover step |
|---|---|---|
| Upper stage while the other player flies the separated booster | 1–2 cm / 10–35 cm | — |
| Stage dropped by the other player (shown the moment it separates) | 2–5 cm / 10–15 cm | — |
| Tumbling, breaking booster flown by the copilot | 15–40 cm / 3–7 m | 10–40 cm |
| Kerbal on EVA: walking, ladder, pushed around | 0–1 cm / 3–8 cm | 1–8 cm |
| Kerbal on EVA falling off the pad and ragdolling | 8 cm / 1.6 m | 2–6 cm |

## Known limits

- A ragdolling kerbal or a breaking-up booster bounces unpredictably, so its replica can be 1–2 m off for a moment
  at each impact. Anything flung suddenly (a kerbal kicked to 27 m/s by a physics glitch) shows up to ~0.5 s late
  on the other game until the stream catches up.
- Vessels far apart (outside the 2.5 km physics range) use LMP's normal sync.
- Two players can't use the same launch site at once. If the other player's vessel is on the pad, your launch is
  refused with a message until it has left. Leftovers nobody controls get KSP's usual "launch site not clear,
  recover?" prompt, and so does debris nobody is flying.
- Saving checks KSP's "clear to save" rules only on the game that presses F5 (no saving in atmosphere or under
  thrust on that game); the other player's ship is saved wherever it is.
- The server keeps the last 5 quicksaves and the last 10 launch saves; named saves are kept until you delete
  them from `Universe/CoopSaves` on the server.
- Both players must run the same LunaCoop build.
- Each game keeps a session log in `GameData/LunaMultiplayer/Logs` (events, status snapshots, ship tracks; the newest 10
  KSP runs). Send it with any bug report; see [playtest.md](playtest.md#5-afterwards).

## Server notes

- If a player's ships don't show up for the others while small things (their status, locks) do, their uploads are
  stuck. Their co-op window shows it in red, and their KSP.log has `[Coop] Uploads are stuck ... packet size (MTU) N`.
  `[Coop] Packet size (MTU) now N` lines show the size the connection settled on.

- The server's `AutoDekessler` setting (minutes between debris clean-ups, in `Config/GeneralSettings.xml`) now spares debris a player
  is controlling or replaying. In plain LMP, a short interval (e.g. 0.5 min) deletes a booster mid-flight.

## Developing

- `Scripts/coop-build.sh` builds the client (Mono msbuild) and server (.NET) and packages `dist/`.
  `--deploy A B` installs into the test copies under `~/KSP-test`.
- Unit tests: `dotnet test LmpCommonTest` (snapshot buffer, prediction, delay estimator, message round-trips).
- Test harness: create `GameData/LunaMultiplayer/Data/coop-dev.txt` (add `autoconnect` to join automatically). The
  game then reads commands from `coop-cmd.txt` and writes `coop-status.txt`, and `track <sec>` logs positions for
  error analysis. Without that file the harness is inactive.
- Editor harness: `editor vab|sph|exit`, then `ed.status`, `ed.ids`, `ed.add <part> <parentId|root> [node] [node]`,
  `ed.loose <part> x y z`, `ed.join <looseRoot> <target>`, `ed.pick <id>`, `ed.move held x y z`, `ed.drop`,
  `ed.delete`, `ed.fuel <id> <res> <amount>`, `ed.workon <id>`, `ed.undo`, `ed.redo`, `ed.load <craft path>`,
  `ed.name`, `ed.launch`, `ed.crew <id> <seat> <First_Kerman|auto|->`, `ed.manifest`, `ed.screen crew|parts`. The status file's `build=`
  line compares this game's parts with the shared build (`local=<hash> doc=<hash>`), its `crew=` line the seats.
  `~/KSP-test/scenario-editor.sh` and `scenario-crew.sh` run the two-game checks (`FAC=sph` for the SPH). Design notes:
  [editor-design.md](editor-design.md).
- The test server is a Debug build, so `Config/DebugSettings.xml` (`MinSimulatedLatencyMs`,
  `MaxSimulatedRandomLatencyMs`, `SimulatedLossChance`) simulates a bad network.
