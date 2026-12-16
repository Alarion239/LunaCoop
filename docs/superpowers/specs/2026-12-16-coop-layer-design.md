# LunaCoop: co-op layer for Luna Multiplayer — design

Date: 2026-12-16
Status: approved in brainstorming, awaiting spec review

## Goal

Turn Luna Multiplayer (LMP) from "independent players sharing a universe" into
**constant collaboration for two players**: one shared clock, shared missions,
flying the same ship together (one pilots, the other watches the identical
cockpit, control can be handed over), or flying different ships at the same
time, including far apart (booster return) and close together (docking, EVA
around the other player's ship).

Problems this fixes, as reported in play:

- Remote ships jump around instead of moving smoothly.
- Remote engines show no flame; the watcher cannot see the pilot's controls.
- Things happen late or don't appear/match between the two screens.
- Time warp splits players into separate subspaces.

## Non-goals

- Principia support (shelved; may be revisited later).
- More than two players. Nothing should *prevent* more, but nothing is designed
  or tested for it.
- Collaborative editing inside the VAB/SPH. Crafts are shared through LMP's
  existing craft library.
- A new server, save format or career sync. LMP's existing ones are kept.

## Base

- Fork: `github.com/Alarion239/LunaCoop`, upstream
  `LunaMultiplayer/LunaMultiplayer`, based on upstream `master` (283 commits
  past the 0.29.2 release currently in use). Upstream fixes stay mergeable, so
  co-op code is kept in its own folders and namespaces where possible, and
  changes to existing LMP files are kept small.
- Client: C#, .NET Framework 4.7.2 (KSP's Mono runtime), built against the
  KSP 1.12.5 managed DLLs from the local install. Server: C#, `net10.0`.
- The fork uses its own protocol version, so a LunaCoop client and a stock LMP
  server (or the reverse) refuse to connect.

## 1. Authority and time

**Single-simulator rule.** At any moment every physics object is simulated by
exactly one game client, its *authority*. All other clients show a *replica*:
the object's parts made kinematic (no forces), placed from the authority's
stream. Physics is never computed twice, so it cannot drift.

**Who is the authority**

- A vessel or kerbal a player controls → that player, unless it is inside a
  bubble (section 1b).
- A vessel nobody controls (debris, station, parked probe) → the **host
  player** (a server setting). If the host leaves, the server hands the role to
  the remaining player.

**Copilot mode (same ship).** The non-pilot's camera, navball, throttle gauge,
staging stack, SAS/RCS/gear/lights/brakes indicators and control-input
indicators are driven by the pilot's cockpit stream. Controls are locked for
the copilot.

**Take / release control.** The copilot requests control; the pilot's client
releases at the next physics step and sends one *full snapshot* (pose, linear
and angular velocity, resources, part states); the new pilot's client turns its
physics on from that snapshot and becomes the authority. A tiny visual blip at
handover is acceptable. The pilot can also release voluntarily.

**Shared clock.** The server owns universal time (UT). Clients follow it and
correct small drift gradually (slew), never with visible jumps. LMP subspaces
are disabled.

**Shared warp.** Either player may request a warp rate. Each client
continuously reports the highest rate it currently allows (KSP forbids or
limits warp in atmosphere, under thrust, near surfaces). The server applies
`min(requested, every client's allowed max)` to everyone. Physics warp is
handled the same way.

### 1b. Bubbles (ships and kerbals near each other)

- Objects controlled by different players that come within **100 m** of each
  other merge into a **bubble**. A bubble only dissolves once every pair is
  beyond **300 m** (hysteresis, so authority does not flip at the threshold).
- One client, the **bubble owner**, simulates everything in the bubble: both
  players' vessels and kerbals and any uncontrolled objects nearby. Owner =
  the player whose object was there first; if that is unclear, the host.
  Ownership does not change while the bubble exists.
- The other player's client becomes a **remote controller**: it sends its
  player's *inputs* (stick, throttle, translation, SAS/RCS, staging, action
  groups, part actions, EVA movement/jetpack/ladder/board/grab keys) to the
  owner. The owner applies them to that player's vessel or kerbal inside its
  single physics world. Both screens show the owner's simulation.
- Forming, splitting and ownership handover use the same full-snapshot
  mechanism as take-control.
- Copilot mode is the special case of a bubble containing one vessel.
- Known cost: the non-owner feels input lag of one round trip. Accepted for
  v1; local prediction of the remote player's own kerbal is milestone 6, made
  mandatory if lag tests under the realistic profile feel bad.

## 2. What is streamed, and how replicas stay smooth

Separate Lidgren channels, so a lost motion packet never blocks an event:

| Stream  | Contents | Rate | Delivery |
|---------|----------|------|----------|
| Motion  | position (body-relative, double precision), rotation, velocity, angular velocity, UT stamp | 50 Hz in bubbles and copilot mode, 10 Hz otherwise | unreliable, sequenced (latest only) |
| Cockpit | throttle, stick, translation, SAS mode, RCS, gear, lights, brakes, action groups, per-engine ignition and throttle | on change plus 10 Hz | unreliable, sequenced |
| Events  | staging, decouple, part destroyed, dock/undock, board/EVA, fairing, parachute, part actions; resource levels at 2 Hz | on occurrence | reliable, ordered |

**Smoothing.** Replicas are rendered at `UT_now − delay`, with
`delay = one send interval + measured jitter` (about 60–100 ms), always
interpolating between two real snapshots (Hermite, using the velocities). If
data stops, extrapolate for at most 0.2 s, then hold until data resumes.

**Engines and cockpit.** Replica engines receive the authority's ignition and
throttle so flame, smoke and sound play; thrust force stays off.

**Events.** Every event carries its UT. Replicas apply it when the rendered
time reaches it, so a staging split happens at the same place on both screens.
The authority assigns IDs to vessels created by the event; replicas never
create their own, so nothing is duplicated.

## 3. Testing and tooling

- **Unit tests without KSP.** Core logic is kept free of Unity/KSP types and
  tested in LMP's existing test projects: interpolation buffer, warp
  arbitration, bubble formation and hysteresis, handover state machine, event
  scheduling.
- **Two local KSP instances.** A second copy of the KSP install; both windowed,
  both connected to a local test server.
- **Lag profiles**, using Lidgren's simulated latency, jitter and loss
  (the server's `DebugSettings.xml`):
  - none;
  - realistic: the measured round trip to the other player over the playit
    tunnel, measured before testing starts;
  - harsh: 150 ms ± 50 ms with 3 % loss.
  Every milestone's local smoke test runs under the realistic and harsh
  profiles.
- **Test saves:** two ships 50 m apart ready to dock; a kerbal on EVA next to
  the other player's ladder; a launch whose booster separates and returns; a
  copilot handover mid-burn.
- **In-game debug panel:** ping, smoothing delay, packet loss, authority/owner
  of each vessel and bubble, current warp limit and who is limiting it.
- **Real play-tests** over the tunnel by both players at the end of each
  milestone.

## 4. Build, install, milestones

- Build on macOS: the server and shared libraries with the .NET SDK (to be
  installed; only runtimes are present today), the client against KSP's
  managed DLLs (Mono `msbuild` or the .NET SDK with reference assemblies,
  whichever builds `net472` cleanly).
- Packaging: a zip of `GameData/LunaMultiplayer` usable on macOS and Windows,
  plus the server build. The existing LMP client, server and world are backed
  up before replacement.

Milestones, each playable on its own:

1. **Toolchain.** The fork builds unchanged; the existing world loads in the
   new server; both players connect.
2. **Shared clock and warp.** Subspaces gone.
3. **Smooth replicas + cockpit stream.** Fixes jumping, missing engine flames,
   invisible controls.
4. **Copilot mode** with take/release control.
5. **Bubbles** with input forwarding: docking and EVA around each other's
   ships.
6. *(Optional, or required by lag tests)* local prediction for the
   non-owner's kerbal.

## Risks

- KSP part modules with hidden physics state (robotics, wheels, parachutes,
  EVA construction) may not survive a snapshot handover cleanly. Mitigation:
  start with the stock parts used in the test saves; extend case by case.
- Making replica parts kinematic may conflict with LMP's existing vessel
  update code. Mitigation: route replicas through one new component and turn
  off LMP's position updates for vessels the co-op layer manages.
- Upstream LMP changes may conflict with the fork. Mitigation: keep co-op code
  isolated; merge upstream at milestone boundaries.
