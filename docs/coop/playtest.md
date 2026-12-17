# First LunaCoop session: checklist

About an hour. Both players need the same build: `dist/LunaCoop-GameData.zip` (its `GameData` folder goes into the KSP
folder, replacing `GameData/LunaMultiplayer`). The host also runs `dist/LunaCoop-Server.zip` as the server. Keep a
copy of the old `GameData/LunaMultiplayer` folder and the old server folder to switch back.

Tick each line. When something is off, note the time (clock on your wall), and carry on.

## 1. Joining (5 min)
- [ ] Both connect; the LunaCoop window shows the other player under PLAYERS.
- [ ] No red line in the LunaCoop window ("Your updates aren't reaching the server"). If there is one, note it: that is
      the invisible-craft problem, and the log line next to it says which packet size was in use.

## 2. Building together (15 min)
- [ ] Both open the VAB: "Building with ..." appears, and parts one player adds show up for the other within a second.
- [ ] Each player starts their own assembly (drop a part in empty space), names it, and switches between assemblies.
- [ ] Seat kerbals in the crew tab; the other player sees the same seats.
- [ ] Join two assemblies into one rocket.
- [ ] Repeat a few steps in the SPH.

## 3. Flying together (25 min)
- [ ] One player launches; the other sees the rocket on the pad and can join it from the LunaCoop window.
- [ ] Hand controls to the copilot mid-flight and take them back; nothing jumps.
- [ ] Stage a booster; the second player switches to the booster and flies it down while the first continues.
      Both ships should look where the other player says they are (say altitudes out loud).
- [ ] A kerbal goes on EVA and walks around the other player's ship.

## 4. Saves (10 min)
- [ ] Quicksave (F5) from flight; both games show the save.
- [ ] Revert to launch: the other player gets a vote, and after "yes" both games go back together.
- [ ] Load a save from the Space Center the same way.

## 5. Afterwards
Both games keep a session log (on by default: Options, General settings, "Co-op session log"; "Open folder" there
opens it). Each start of KSP makes a new folder in `GameData/LunaMultiplayer/Logs`, named after the date and time, for
example `Session-2026-12-17_20-05-12`, and the newest 10 are kept. Restarting KSP does not lose it.

If anything was off, send both players' session folders from that evening (zip the `Logs` folder), with the times you
noted. The `KSP.log` next to the game (`KSP_x64.exe` on Windows, `KSP.app` on a Mac) helps too, but only until KSP
starts again, which overwrites it.

What is in a session folder:
- `events.log`: every LunaCoop/LMP log line and every error, stamped with UTC time and game time, so both players'
  logs line up.
- `status.log`: a snapshot every 2 s: scene, connection and packet size, game time and warp, the ship flown and who
  controls it, every ship nearby, and how far behind each replayed ship is.
- `track.csv`: where every nearby ship was, 5 times a second. `Scripts/coop-compare-tracks.py A.csv B.csv` shows how
  far each game's view of the other player's ships was from where they really were, and when it was worst.

A session folder grows by a few MB per hour of flying.
