# Changelog

## 0.5.4

- Fixed: cut points a friend melted with the stinger often stayed on their screen, even though the piece was already loose for the host. A lookup of a destroyed part removed its record before the host had announced it.
- Fixed: things a friend threw or let go of slowed to a crawl a moment later. The host kept steering them toward the last reported position after the updates stopped.
- While the host is in the hab, on the shift summary or loading, friends now wait for the next ship instead of staying on the old one.
- Fixed: the 0.5.2 download on GitHub called itself 0.5.3 and showed other players as simple figures instead of astronauts. A half-finished change to load the model from a separate file had been included by mistake. The Nexus download was not affected.
- Thanks to the player who tracked down the first two bugs and sent fixes.
- Works with 0.5.2 and 0.5.3, but the fixes need the host on 0.5.4, so update everyone.

## 0.5.2

- New: power breaker boxes and pickups (oxygen and fuel canisters, medkits, coolant cans, fuses) are shared too, as are other one-time objects on the ship. Refills, damage, money and achievements stay with the player who pressed the button.
- Everyone needs 0.5.2: it can't connect to 0.5.1 or older.

## 0.5.1

- New: door switches, airlock / room pressure panels and space truck part extraction are shared. If two players press panels for the same door or airlock at nearly the same time, each PC carries the presses out one after another, so the door ends up the same for everyone.
- Explosions are shared even on PCs where the mod can't hook the game's explosion code (the log said "Could not hook ElementalUtils.MarkGroupAsExploding").
- 0.5.1 couldn't connect to 0.5.0 or older.

## 0.5.0

- New: shared career. When the host is in a Career shift, friends use the host's upgrades and money and play by Career rules (see the readme).
- Dying no longer drops you out of the shared ship while the death screen is up.
- Host and friends should all update. Older versions can still connect, but without the shared career.

## 0.4.1

- Fewer stuck pieces: if a piece is loose for the host but still attached to the ship for a friend (or joined to different parts), the friend's game now notices, asks the host which parts belong together, and fixes it. Each fix is written to the log as "Repaired piece #...".
- Joint breaks that refer to pieces cut differently on a friend's PC are no longer turned into "break everything", which could knock extra parts loose.
- The first save backup is now labelled "first backup (always kept)" as the readme says (0.4.0 called it "before co-op mod"; those are still kept).
- New counters in the "Sync stats" log lines to make bug reports clearer.
- Works with 0.4.0, but update everyone to get the fixes.

## 0.4.0

- Other players now appear as an astronaut, with suit accents in their player colour. Tool beams and ropes start from the astronaut's right hand. (The Space Engineers astronaut from 0.3.0 is gone.) You can switch back to the simple figures in the F7 window.
- New: automatic save backups (see above).
- Hardened against malformed network data.
- Works with friends on 0.2.0 or 0.3.0, but update everyone to see the same thing.

## 0.2.0

- You can now see other players' grapple ropes, tethers, stinger beams (with sparks and the orange melt glow on the part) and splitsaw shots. These use the game's own rope, beam and spark effects.
- Player figures no longer pick up a glowing material.
- Host and friends must all update; 0.2.0 can't connect to older versions.

## 0.1.1

- Fixed: cut points melted by a friend's stinger now melt on the host too (this caused pieces to be loose for one player and attached for the other).
- Fixed: the game's repeated "piece came loose" events were relayed thousands of times, which could make pieces stutter on friends' screens.
- New: resting pieces are slowly re-checked against the host and put back if they drifted.
- New: every 30 seconds a "Sync stats" line goes into the log, so bug reports show what went wrong even without detailed logging.
- Host and friends must all update; 0.1.0 and 0.1.1 can't connect to each other.
