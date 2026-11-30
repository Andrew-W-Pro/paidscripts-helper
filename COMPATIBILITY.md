# Never locking owners out

Paidscripts will change over time: how scripts are locked, how signing in works. These four rules make sure that someone who owns a script can always keep playing it, whatever changes.

## 1. Players read every older format, forever

- Every locked file says its format version (`"paidscripts_locked": 1`).
- A new version is **added** to the list of versions the players read (`LockedFile.ReadableVersions`), never swapped in. The code for version 1 stays.
- Frozen locked files for every version, with the exact points they must open to, are kept by the Paidscripts team and checked before every release. If a change breaks one, it does not ship.
- A file in a version the player does not know yet is refused with a clear message: "Open the Paidscripts helper to update it."

## 2. The site keeps talking to older players

- Players tell the site which versions they read (`formats` in `/api/player/licenses` and `/api/player/file`). A player that sends nothing reads version 1.
- The site only sends a file in a version that player reads. Until most people have updated, it keeps making version 1 files for older players.
- Sign-in and passes: the site keeps accepting the older pass and sign-in for a long overlap after a change, and never turns off the old one while people still use it.

## 3. Owned scripts move over by themselves

- What someone owns lives on the site, not in the file. Each copy is made for its owner anyway, so the site can make a fresh copy in a newer format at any time.
- The licenses list can say, per video, which format the site now makes (`"format": 2`). If the player reads that format and the copy it has is older, the next Sync fetches it again. Nothing to buy again, nothing to do.

## 4. The helper keeps itself and its players up to date

- When the helper carries a newer MultiFunPlayer plugin than the one set up, it puts the new one in by itself when it starts.
- The site can say what the newest helper is (`GET /api/player/version` gives `{helper, plugin, download, note}`). When a newer helper is out, a button in the helper's sidebar says so. The download address must be on the site itself, any other address is ignored.
- Scripts already on the PC keep working until the person updates.

## And if the site ever ends

The final unlock (`final-unlock.json`) and the keepers' release (`shutdown-release.key`) open everything with no sign-in. See the locked format spec at https://paidscripts.fun/tools/players.
