# Building together: design

Two or more players in the same VAB (or SPH) build one craft at the same time and see each other's changes live.
The editor can also hold several separate assemblies, for example an upper stage and a booster, built side by side and
joined later.

## What exists already

- No KSP multiplayer mod has synced the editor. KMP, DMP and LMP only share finished `.craft` files through a craft
  library, and LMP's EVA-construction sync sends whole vessel protos.
- Stock KSP already keeps loose parts. A part dropped where it can't attach stays where it was. It is frozen, drawn
  ghosted (layer 1) and left out of `EditorLogic.ship`. Clicking a loose part picks its whole cluster. Stock throws
  loose parts away on Load, New, Save and Launch, and it only attaches to parts of `EditorLogic.ship`.
- Stock undo stores the whole ship as a craft `ConfigNode` after each change (`SetBackup`). `RestoreState` destroys
  the ship and loads the backup again. It leaves loose parts and the part on the cursor alone.

## The model

### One shared build per building

The server keeps a **shared build** for the VAB and one for the SPH, saved in `Universe/CoopEditor/`. Players in the
same building share it. The build stays when everyone leaves, even across a server restart, so building can continue
another day.

A build is a set of **part records**, keyed by the part's `persistentId`:

- A record is the body of the part's `PART` node in KSP's own craft format (`part`, `pos`, `rot`, `attN`, `srfN`,
  `link`, `sym`, `MODULE`, `RESOURCE` and so on).
- References between parts use the `persistentId` instead of the `craftID`, so a record means the same thing in every
  game.
- The `link` values make the parts into trees. Every tree is an **assembly**.
- One assembly is the **craft**: it carries the ship name, and new players start on it.

### Who changes what

- **Changes are sent as patches.** After every editor change (pick, drop, attach, delete, offset, rotate, tweak,
  undo, staging), the game writes its parts as records. It compares them with what it last sent or received and sends
  only the entries that changed, for example `attN:top`, `pos`, or `MODULE#2`.
- **The server merges patches entry by entry, last writer wins.** Two players attaching parts to the same tank at
  the same moment both succeed, because each patch touches a different `link` and `attN` entry of the tank.
- **Holding a part locks it.** Picking a part (or taking a new one from the parts list) makes its subtree **held** by
  that player until it is dropped, attached or deleted.
  - The server refuses any change to another player's held parts.
  - The game refuses to pick them up, or to attach anything to them.
  - Other players see a held subtree follow its holder's cursor (about 10 updates a second), tinted in the holder's
    colour and labelled with their name.
  - If two players pick the same part in the same instant, the server keeps the first. The second player's part
    goes back where it was, with a short message.
- **The game is authoritative for its own pending changes.** A change made locally is never undone by an older echo
  from the server. When the server's merged result differs from what the game shows, the game rebuilds that assembly.
  - Before rebuilding, the game sends what it changed since its last commit.
  - It then rebuilds from the server's build **with its own unanswered commits laid over it**, in order. So a part it
    just deleted, attached or picked up stays that way, even when a partner's change to the same craft arrives first.
  - A commit the server refuses is dropped from that overlay, and its parts are rebuilt as the server has them. If
    the refused commit also put something down, the game sends that release again, so nothing stays held.
- **Parts keep their `persistentId`.** KSP hands out new ids whenever it loads a craft while the old parts are still
  registered: on Undo, Redo and every rebuild, and for the part in hand. After each `RestoreState` the game puts back
  the ids the undo step recorded (and those of the part in hand), and fixes KSP's id registry to match. Otherwise an
  undo would look like the whole craft being deleted and built anew.
- **A rebuilt part's first frames don't count as a change.** Parts settle their module state over a few frames after
  they load. That drift becomes the new base, but how parts hang together (`link`, `attN`, `srfN`, `sym`) never does,
  so a part the player attaches in those frames still goes out.
- **If a change can't apply because its part is gone, that part is left loose where it was.** For example, a player
  attaches to a tank that the other player has just deleted.

### Applying a change

- **The assembly you work on** (`EditorLogic.ship`) is rebuilt the way KSP's own Undo rebuilds it: the new state is
  pushed as an undo step and restored. Everything KSP saves in a craft file comes across: symmetry, struts and fuel
  lines, fairings, staging, action groups and resources. The part on your cursor stays in your hand.
- **Other assemblies** are loaded with `ShipConstruct.LoadShip` and left loose (frozen, layer 1), just as if they
  had been dropped there.
- **Only assemblies a change touched are rebuilt.**

### Several assemblies ("multiple heads")

- **Each player works on one assembly at a time.** It is that player's `EditorLogic.ship`, so the parts count,
  engineer's report, staging and delta-v are about it. All other assemblies are loose in that player's game. Players
  can work on different assemblies at the same time.
- **Start a new assembly** by dropping a part in empty space, as in stock.
- **Work on** an assembly in the LunaCoop window to make it yours. The one you had becomes loose.
- **Join assemblies** the stock way: pick up a loose assembly by clicking it, then attach it to the one you work on.
  It attaches by its own root part, as merging a craft does. To attach it by another part, re-root it first.
- **Launch** launches the assembly you work on.
- **Names.** The craft's name is the build's `ShipName`; other assemblies have theirs in `EditorDoc.Names` (root id →
  name, merged per assembly like the crew). A name follows its assembly to a new root and goes when the assembly is
  attached under another. Switching assemblies sets the name box (KSP's reload leaves it alone). A rocket brought
  back by a revert to an unnamed assembly gives it the name it flew under.
- Loose assemblies are kept in the shared build (stock would drop them) and survive Load, New and leaving the
  building.

### Undo

- **Ctrl+Z steps back through your game's own history of the assembly you work on.** That history includes your
  partner's changes, because each change you receive is pushed as an undo step. The result of an undo is a normal
  change and goes to everyone. Ctrl+Y brings it back.
- **Switching to another assembly starts a fresh undo history.** Otherwise Undo would load the old assembly in place
  of the new one.

### Load, New, Save, Launch

- **Load and New** replace the assembly you work on, for everyone. Loose assemblies stay.
- **Merge** puts the loaded craft on your cursor, as in stock.
- **Save** writes the assembly you work on to your own craft file.
- **Launch** launches the assembly you work on and takes you to the pad. The shared build is unchanged: when you come
  back (or revert to the VAB) it is still there, as in stock. The other players get a short message, and they can
  **Join** your flight from the crew list.
- **When a player leaves the building** while holding parts, those parts are dropped where they were, as a loose
  assembly. Nothing is lost.
- **Joining a building:**
  - If the shared build is empty, your current craft becomes the shared build.
  - Otherwise your editor loads the shared build (assemblies, ship name). Your undo history is cleared, so Undo can't
    bring back your old craft over the shared one.

## Defaults I picked

| Choice | Default | Why |
|---|---|---|
| Who sees whose build | Everyone in the same building | Simple, no lobby; the SPH and VAB are separate builds |
| Conflicts | Entry-level merge, last writer wins; held parts are locked | Concurrent edits on different parts both survive |
| Undo | Steps back through what you saw, partner's changes included | Undo stays the stock mechanism; Ctrl+Y recovers anything |
| Partner's held part | Shown following their cursor, tinted, with their name | You see what they are about to do |
| Launch | Launches the assembly you work on; the build stays for the rest | Matches stock (the craft is still there when you return) |
| Leaving while holding | Held parts stay, loose | Nothing is lost by accident |
| Persistence | Saved on the server per building | Building can continue in a later session |

## Messages

There is one message type, `VesselCoopEditorMsgData` (vessel subtype `CoopEditor`). Everything except `Pose` is
reliable and ordered.

| Kind | From | Carries |
|---|---|---|
| `Join` / `Leave` | client | building |
| `Commit` | client | commit id, patches (create / patch / remove per part), holds taken and released, craft root change, ship name |
| `Pose` | client and server, unreliable | held root id, position, rotation |
| `Snapshot` | server | the whole build (records, holds, craft root, name) |
| `Update` | server | revision, author, commit id, the patches as applied, holds, craft root, name |
| `Reject` | server | commit id, reason, current records of the parts it touched |
| `Notice` | server | text |

The merge, patch and tree logic lives in `LmpCommon/Coop/EditorDoc.cs`, so the server and both games run the same
code, and it has unit tests.

## Known limits

- **Positions are compared with a 0.5 mm tolerance** (`EditorRecord.SamePose`). Rebuilding an assembly puts its parts
  back a few hundredths of a millimetre off; compared exactly, each game would send the other's rounding back forever.
- **Rebuilds are not free.** Applying a change to your assembly rebuilds it like Undo does: a short hitch on very
  large craft, and any part action windows on it close.
- **Two players changing the same field of the same part at once** (for example both dragging one fuel slider): the
  last one wins.
- **Crew is shared per part.** The build carries a crew map (persistentId → kerbal per seat, `CREW` line in the save).
  A commit carries only the parts whose seats changed, and the server merges it, so two players seating kerbals in
  different pods at once both keep theirs; the same pod at once: the last one wins. A pod placed in one game gets
  its crew from that game; the other game waits 3 s before deciding one it didn't place. After a rebuild KSP refills
  the seats with its default crew, and the shared crew is laid back over it a few frames later. A kerbal the other
  game doesn't have available is left out.
- **Struts and fuel lines can't join two assemblies.** As in stock, they work only within one assembly. Their target
  is stored by `persistentId`, so they find the same part in every game.
- **Undoing an attach removes the attached parts**, as in stock (they were loose before, and the undo step only knows
  the craft). Redo brings them back, with the same parts.
