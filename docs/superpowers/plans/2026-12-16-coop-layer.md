# LunaCoop Co-op Layer Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make Luna Multiplayer a two-player co-op game: one shared clock and shared warp, smooth remote ships with live engines and controls, and a copilot mode with take/release control.

**Architecture:** Pure, Unity-free logic (clock math, warp arbitration, snapshot interpolation, jitter estimation, handover state) lives in `LmpCommon/Coop/` and is unit-tested in `LmpCommonTest` (net10.0, MSTest). Thin KSP adapters in `LmpClient/Systems/Coop*` feed it data and apply its results; the server side of shared warp lives in `Server/System/SharedWarpSystem.cs`. New network messages ride on Luna's existing Warp and Vessel message families, on their own Lidgren channels.

**Tech Stack:** C# 7.3 (client/LmpCommon must compile for net472 under KSP's Mono), .NET 10 for server/tests, Harmony 2, Lidgren, Unity IMGUI. Build: `Scripts/coop-build.sh` (Mono msbuild for the client, `~/.dotnet/dotnet` for the server); tests: `~/.dotnet/dotnet test LmpCommonTest`.

Spec: `docs/superpowers/specs/2026-12-16-coop-layer-design.md`.

---

## Ground rules

- C# 7.3 only in `LmpCommon` and `LmpClient` (no records, switch expressions, target-typed `new()`, nullable annotations).
- Every new `LmpClient` `.cs` file must be added as `<Compile Include="..."/>` in `LmpClient/LmpClient.csproj` (old-style project). `LmpCommon` and the server are SDK-style and pick files up automatically.
- Co-op behaviour is only active when the server's `WarpMode` is `Shared` (new value). Stock behaviour is untouched otherwise, so upstream merges stay easy.
- After each milestone: `Scripts/coop-build.sh --deploy A B`, run the test server (`~/KSP-test/start-test-server.sh`, port 8801) and smoke-test with the two KSP copies under the lag profiles from Task 0.

## File map

| File | Responsibility |
|---|---|
| `LmpCommon/Enums/WarpMode.cs` | add `Shared = 2` |
| `LmpCommon/Coop/SharedClock.cs` | anchor-based clock: offset(t) = baseOffset + (rate-1)(t - anchor) |
| `LmpCommon/Coop/WarpArbiter.cs` | per-player requested rate + max allowed rate → effective rate, limiting player |
| `LmpCommon/Coop/CoopMath.cs` | `Vec3d`, `Quatd` minimal double math (Unity-free) |
| `LmpCommon/Coop/Snapshot.cs` | one motion sample (UT, position, velocity, rotation, angular velocity) |
| `LmpCommon/Coop/SnapshotBuffer.cs` | ordered buffer; Hermite position, slerp rotation, ≤0.2 s extrapolation, hold |
| `LmpCommon/Coop/DelayEstimator.cs` | adaptive render delay from arrival lag (handles clock skew + jitter) |
| `LmpCommon/Message/Data/Warp/WarpShared*MsgData.cs` | shared-warp messages |
| `LmpCommon/Message/Data/Vessel/VesselCoopMotionMsgData.cs`, `VesselCoopCockpitMsgData.cs`, `VesselCoopControlMsgData.cs` | replica motion, cockpit state, control request/handover |
| `Server/System/SharedWarpSystem.cs` | server authority for shared warp |
| `LmpClient/Systems/Warp/SharedWarp*.cs` | client side of shared warp |
| `LmpClient/Systems/CoopReplica/*` | send motion/cockpit for vessels we control; drive loaded remote vessels from the buffer |
| `LmpClient/Systems/CoopControl/*` | copilot take/release control |
| `LmpClient/Windows/Coop/*` | co-op panel (players, warp, take/release control) + net debug |
| `Scripts/coop-build.sh` | build, package, deploy to test installs |

---

## Task 0: Toolchain (Milestone 1)

- [x] Install .NET 10 SDK to `~/.dotnet` (re-copy the `dotnet` host to a fresh inode if macOS SIGKILLs it after an in-place update).
- [x] Copy `KSP.app/Contents/Resources/Data/Managed/*.dll` into `External/KSPLibraries/` (gitignored).
- [x] Unpack the five `packages.config` NuGet packages into `External/Nuget/<Id>.<Version>/` (gitignored).
- [x] `Scripts/coop-build.sh` builds client + server and packages `dist/GameData` exactly like the release layout.
- [x] Test installs: `~/KSP-test/KSP-A`, `KSP-B` (APFS clone), players `CoopA`/`CoopB`, server copy in `~/KSP-test/server` on port 8801, unlisted, website off, world copied from `~/LMPServer/Universe`.
- [ ] Smoke: both copies connect to the unchanged fork; the copied world loads; a vessel from the world is visible in the tracking station.
- [ ] Lag profiles: edit `~/KSP-test/server/Config/DebugSettings.xml` (`MinSimulatedLatencyMs`, `MaxSimulatedRandomLatencyMs`, packet-loss setting if present). Realistic = 60 ms + up to 40 ms random; harsh = 150 ms + up to 100 ms random.
- [ ] Commit `Scripts/coop-build.sh`, `.gitignore` change.

## Task 1: SharedClock (pure)

**Files:** Create `LmpCommon/Coop/SharedClock.cs`; Test `LmpCommonTest/Coop/SharedClockTest.cs`.

Semantics: the server keeps one subspace offset. While warping at rate `r` from server-clock anchor `a`, the subspace offset at server clock `t` is `baseOffset + (r - 1)·(t - a)`. Changing rate folds the elapsed warp into `baseOffset` and moves the anchor.

```csharp
public sealed class SharedClock
{
    public double BaseOffset { get; private set; }
    public double AnchorServerClock { get; private set; }
    public float Rate { get; private set; } = 1f;
    public SharedClock(double baseOffset) { BaseOffset = baseOffset; }
    public double OffsetAt(double serverClock) => BaseOffset + (Rate - 1d) * Math.Max(0d, serverClock - AnchorServerClock);
    public double GameTimeAt(double serverClock) => serverClock + OffsetAt(serverClock);
    public void SetRate(float rate, double serverClock) { BaseOffset = OffsetAt(serverClock); AnchorServerClock = serverClock; Rate = rate; }
    public void Load(double baseOffset, double anchor, float rate) { BaseOffset = baseOffset; AnchorServerClock = anchor; Rate = rate; }
}
```

Tests: rate 1 keeps offset constant; rate 10 for 5 s adds 45 s; folding twice (10× for 2 s then 100× for 1 s) = 18 + 99; game time is monotonic across rate changes.

- [ ] Write tests → run (fail) → implement → run (pass) → commit.

## Task 2: WarpArbiter (pure)

**Files:** Create `LmpCommon/Coop/WarpArbiter.cs`; Test `LmpCommonTest/Coop/WarpArbiterTest.cs`.

Rates are KSP indices with a mode: `WarpMode` high (rails, indices 0..7) and low (physics, 0..3). Model a request as `(bool physics, int index)`.

```csharp
public struct WarpLevel { public bool Physics; public int Index; ... }
public sealed class WarpArbiter
{
    public void SetPlayerLimits(string player, int maxRailsIndex, int maxPhysicsIndex);
    public void RemovePlayer(string player);
    public void Request(string player, WarpLevel level);   // latest request wins, from anyone
    public WarpLevel Effective { get; }                    // request clamped to min over players
    public string LimitingPlayer { get; }                  // who clamped it, or null
    public bool Recompute();                               // returns true when Effective changed
}
```

Rules: rails request clamped to `min(maxRailsIndex)`; if that min is 0 and the request was rails > 0, fall back to physics warp clamped to `min(maxPhysicsIndex)` only if the request was physics (never convert rails→physics silently: rails clamps to 1×). A player whose limit drops below the current effective level forces a recompute (e.g. Anya enters atmosphere → warp drops for both). Index 0 = 1×.

Tests: single player unclamped; two players min; limiting player reported; removing the limiting player lifts the limit; physics requests clamp to physics limits; rails request with a player at max 0 → 1×.

- [ ] Write tests → fail → implement → pass → commit.

## Task 3: Shared-warp messages + server (Milestone 2)

**Files:**
- Modify `LmpCommon/Enums/WarpMode.cs` (add `Shared = 2`), `Server/Settings/Definition/WarpSettingsDefinition.cs` XML comment.
- Modify `LmpCommon/Message/Types/WarpMessageType.cs`: `SharedRequest = 6, SharedLimits = 7, SharedState = 8`.
- Create `LmpCommon/Message/Data/Warp/WarpSharedRequestMsgData.cs` (`PlayerName, bool Physics, int Index`), `WarpSharedLimitsMsgData.cs` (`PlayerName, int MaxRails, int MaxPhysics`), `WarpSharedStateMsgData.cs` (`bool Physics, int Index, float Rate, double BaseOffset, double AnchorServerClock, int SubspaceId, string LimitingPlayer, string RequestedBy`).
- Register in `LmpCommon/Message/Client/WarpCliMsg.cs` and `Server/WarpSrvMsg.cs` `SubTypeDictionary`.
- Create `Server/System/SharedWarpSystem.cs`; route in `Server/Message/WarpControlMsgReader.cs`; send current state on handshake/subspace sync; recompute on disconnect (`Server/Client/ClientConnectionHandler.cs`).
- In Shared mode: ignore `NewSubspace`/`ChangeSubspace` to other ids (pin everyone to the single canonical subspace), make `VesselMsgReader` position persistence unconditional, persist `BaseOffset` to the canonical subspace on every rate change (so `Subspace.txt` stays valid).

The server converts KSP rate index to a numeric rate using the stock tables (rails: 1,5,10,50,100,1000,10000,100000; physics: 1,2,3,4) — the client sends `Rate` too in `SharedRequest` so modded tables still work; server trusts the clamped index's rate reported by the requester.

Serialization round-trip tests for the three messages in `LmpCommonTest/SerializationTests.cs` style.

- [ ] Messages + round-trip tests → server system → build → commit.

## Task 4: Client shared warp (Milestone 2)

**Files:** Create `LmpClient/Systems/Warp/SharedWarpController.cs`; modify `WarpSystem.cs`, `WarpEvents.cs`, `WarpMessageHandler.cs`, `WarpMessageSender.cs`, `Harmony/TimeWarp_setRate.cs`, `Harmony/TimeWarp_setMode.cs`, `TimeSync/TimeSyncSystem.cs`, `MainSystem.cs` (Shared treated like None for revert/quickload), status window warp display.

Behaviour:
1. `TimeWarp.SetRate` prefix: in Shared mode, unless `SharedWarpController.Applying` is true, convert the call into `SharedRequest(physics = TimeWarp.WarpMode == LOW, index)` and return false. Rate-0 requests (stop) go through the same path so either player can stop warp.
2. `SharedState` handler (Unity thread): load the clock (`SharedClock.Load`), set `Applying = true`, `TimeWarp.fetch.Mode = physics ? LOW : HIGH`, `TimeWarp.SetRate(index, instant: false)`, `Applying = false`; show "Warp ×N (requested by X)" or "Warp limited to ×N by Y".
3. `CurrentSubspaceTime` in Shared mode = `SharedClock.GameTimeAt(ServerClockSec)`. `CurrentSubspace` never becomes -1; `CheckWarpStopped`/`RequestNewSubspace` routines are not set up.
4. Limits routine (every 500 ms in flight): `maxRails` = `TimeWarp.fetch.GetMaxRateForAltitude(alt, body)` for the active vessel (landed/prelaunch → 7), 0 if the active vessel has an engine producing thrust or `vessel.geeForce > 0.1` while not landed; `maxPhysics` = 3 (0 when spectating is irrelevant). Outside flight scene: 7/3. Send only on change.
5. TimeSync: in Shared mode skip `SkewClock` when the current rate ≠ 1 and use a tolerance of `max(25 ms, 0.05 s × rate)` before `SetGameTime`; at 1× keep the existing skew logic.
6. Status window: single row "Shared time — ×N", plus limiting player.

- [ ] Implement → build → deploy → smoke: A warps ×100 in orbit, B follows; B in atmosphere limits A; either can stop; times agree within 0.1 s after stop → commit.

## Task 5: Coop math + SnapshotBuffer + DelayEstimator (pure, Milestone 3)

**Files:** Create `LmpCommon/Coop/CoopMath.cs`, `Snapshot.cs`, `SnapshotBuffer.cs`, `DelayEstimator.cs`; Tests `LmpCommonTest/Coop/SnapshotBufferTest.cs`, `DelayEstimatorTest.cs`.

- `Vec3d` (x,y,z doubles; +,-,*, Dot, Length, Lerp), `Quatd` (x,y,z,w; Normalize, Dot, Slerp shortest-path).
- `Snapshot { double Ut; Vec3d Pos; Vec3d Vel; Quatd Rot; Vec3d AngVel; }` — positions/velocities in the **body-fixed frame** of the vessel's main body (frame-independent of floating origin, Krakensbane and inverse rotation).
- `SnapshotBuffer`: `Add(Snapshot)` keeps order, drops duplicates/out-of-order older than the oldest kept, caps at 64; `bool TrySample(double ut, out Snapshot s, out SampleKind kind)` → `Interpolated` (cubic Hermite on Pos using Vel·dt tangents, Vel lerp, Rot slerp), `Extrapolated` (≤ 0.2 s past newest: Pos + Vel·dt, Rot integrated by AngVel), `Held` (beyond 0.2 s: newest extrapolated to 0.2 s), `None` (empty). Sampling before the oldest returns the oldest.
- `DelayEstimator`: feed `(localUtAtArrival - snapshotUt)` per packet; keeps EWMA mean and mean deviation; `Delay = clamp(mean + 2·dev + sendInterval, 0.05, 1.0)`; changes are slewed ≤ 10 % per second so playback never jumps.

Tests: Hermite hits both endpoints exactly and is smooth at the midpoint for constant velocity (error < 1e-6 m); circular-orbit-like samples at 2 km/s interpolate with error < 1 m at 25 Hz; extrapolation stops at 0.2 s; out-of-order insert is sorted; slerp takes shortest path; estimator converges to mean + 2·dev under synthetic jitter and slews.

- [ ] Write tests → fail → implement → pass → commit.

## Task 6: Replica motion + cockpit messages (Milestone 3)

**Files:**
- `LmpCommon/Message/Types/VesselMessageType.cs`: add `CoopMotion`, `CoopCockpit`, `CoopControl`.
- Create `VesselCoopMotionMsgData` (`VesselId, int BodyIndex, double Ut, double[3] Pos, double[3] Vel, double[4] Rot, double[3] AngVel`), `VesselCoopCockpitMsgData` (`VesselId, double Ut, float MainThrottle, Pitch, Yaw, Roll, X, Y, Z, WheelThrottle, WheelSteer, bool Sas, int SasMode, bool Rcs, bool Gear, bool Lights, bool Brakes, int CurrentStage, int EngineCount, uint[] EngineFlightIds, bool[] EngineIgnited, float[] EngineThrottle`), `VesselCoopControlMsgData` (`VesselId, string FromPlayer, int Kind (Request=0, Release=1, Deny=2), handover snapshot fields as motion`).
- `LmpCommon/Message/Client/VesselCliMsg.cs` / `Server/VesselSrvMsg.cs`: register; give the coop types their own channels (motion: `UnreliableSequenced` channel 20, cockpit: channel 21, control: `ReliableOrdered` channel 22) via the existing per-subtype channel hook (add one if the wrapper has a fixed channel).
- `Server/Message/VesselMsgReader.cs`: relay coop subtypes to all other clients (no persistence).
- Round-trip serialization tests.

- [ ] Implement → tests pass → server builds → commit.

## Task 7: Client CoopReplicaSystem (Milestone 3)

**Files:** Create `LmpClient/Systems/CoopReplica/CoopReplicaSystem.cs`, `CoopReplicaMessageSender.cs`, `CoopReplicaMessageHandler.cs`, `CoopFrames.cs` (KSP ⇄ body-fixed conversion), `CoopReplicaApplier.cs` (pose/velocity/cockpit apply), `CoopCockpitCapture.cs`. Modify `VesselPositionSys` / `VesselFlightStateSys` to skip vessels the replica system drives (`CoopReplicaSystem.IsDriven(vesselId)`).

Sending (vessels we hold the Control lock for, or Update lock when nobody controls; loaded and unpacked only):
- Motion at 50 Hz from `TimingManager.TimingStage.BetterLateThanNever` in FixedUpdate, stamped with `Planetarium.GetUniversalTime()`; body-fixed conversion:
  `pos = body.transform.InverseTransformPoint(vessel.CoMD)` (use `body.BodyFrame`-consistent transform), `vel = body.transform.InverseTransformDirection(vessel.srf_velocity)`, `rot = Inverse(body.transform.rotation) * vessel.transform.rotation`, `angVel = InverseTransformDirection(vessel.angularVelocityD in world)`.
  Use 10 Hz when no other player has this vessel loaded (we don't know → 25 Hz if any other player's vessel is within 25 km, else 10 Hz).
- Cockpit at 10 Hz and immediately on change of SAS/RCS/stage/engine ignition.

Receiving (loaded, unpacked remote vessels, including the spectated active vessel):
- Buffer per vessel; each `LateUpdate` sample at `UT - delay` and place the vessel: per part `transform.position = worldCoM + worldRot·(part.orgPos - comOffset)`, `rotation = worldRot·part.orgRot` (as Luna's `SetVesselPositionAndRotation`), skipping parts flagged missing; in FixedUpdate set every part's `rb.velocity = worldVel - Krakensbane.GetFrameVelocity()` and `rb.angularVelocity` so the physics step between frames stays consistent.
- Engines: for each engine flight id, if ignited and not active → `engine.Activate()`; if not ignited and active → `engine.Shutdown()`; set `ctrlState.mainThrottle` via the existing FlyByWire hook so FX follow throttle.
- Cockpit for the spectated active vessel: write `FlightInputHandler.state` (throttle gauge, inputs gauges), SAS/RCS toggles via `vessel.ActionGroups.SetGroup` only on change with a re-entrancy guard so Luna's AG sync doesn't echo, `vessel.Autopilot.SetMode`, and `StageManager` current stage.
- When a vessel becomes packed (warp, distance) the replica stops driving it and Luna's orbit sync takes over.

- [ ] Implement → build → deploy → smoke under lag: A launches, B watches from KSC/tracking and switches to A's vessel: smooth motion, flames on, throttle gauge moves; staging on A appears on B → commit.

## Task 8: Copilot take/release control (Milestone 4)

**Files:** Create `LmpClient/Systems/CoopControl/CoopControlSystem.cs` (+Sender/Handler). Modify `VesselLockSys/VesselLockEvents.cs` hook points.

- "Take control" (copilot): sends `CoopControl.Request` to the pilot (server relays to all; pilot filters by vessel).
- Pilot client on Request: immediately sends a final motion snapshot + cockpit, then `CoopControl.Release` with that snapshot, then releases the Control lock (`LockSystem.ReleaseControlLock`) — Luna's existing "lock released while spectating → acquire Control" path makes the copilot the pilot. The old pilot starts spectating automatically when the new pilot's lock arrives.
- New pilot, on acquiring Control after a Release: place the vessel at the handover snapshot extrapolated to the current UT (`pos + vel·Δt`), set rb velocities, zero local controls to the snapshot's throttle (not 0 — keep the burn going), keep SAS mode.
- "Release control" (pilot): sends Release + releases the lock; the other player in the vessel is offered control (on-screen message with a Take button).
- Screen messages: "X took control", "You are copilot — press [Take control]".

- [ ] Implement → smoke: mid-burn handover both ways under realistic lag; no visible jump > 1 m; throttle continues → commit.

## Task 9: Co-op window (UI)

**Files:** Create `LmpClient/Windows/Coop/CoopWindow.cs`, `CoopDrawer.cs`; toggle from Status window and a hotkey (Alt+C? — use Mod+K? keep: toolbar status window toggle). Contents:
- Shared time: ×rate, requested by / limited by.
- Each player: name, scene, vessel, role in my vessel (Pilot / Copilot).
- Buttons: Take control / Release control (when applicable), Warp stop.
- Net: ping, render delay, motion packets/s, extrapolation/hold count.

- [ ] Implement → smoke → commit.

## Task 10: Lag + regression smoke pass, packaging

- [ ] Realistic and harsh lag profiles: launch + booster separation, warp negotiation, copilot handover, docking approach with two pilots, EVA near other ship.
- [ ] Fix every bug found (each with a commit).
- [ ] `Scripts/coop-build.sh`; README section `docs/coop/README.md` with install steps for both players (macOS + Windows) and server setup (`WarpMode=Shared`).
- [ ] Push `coop` branch.

## Deferred (Milestone 5/6, not in this plan's done criteria)

Bubbles with input forwarding and local kerbal prediction need the replica + control layers above to be stable first; they get their own plan after play-testing this one.
