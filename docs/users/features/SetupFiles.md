# Setup Files: Moving a Loadout to Another Computer

A setup file (`.lpd`) holds a whole loadout in one file: which mods it uses, their settings, load orders, and any
files you changed yourself. Import it on another computer with Lilypad to get the same setup there, on Windows
or Linux. Lilypad never syncs files between computers in any other way.

## Exporting a loadout
1. Open :material-view-carousel: My Loadouts from the home page.
2. On the loadout's card, click the export button ("Export this loadout to a setup file").
3. Choose where to save the file.

Mods from Nexus Mods are not stored in the file: the other computer downloads them again, so it needs to be
signed in to Nexus Mods (Premium makes this one click). Everything else, such as mods from other websites and
your own changes, is stored in the file. If the loadout is applied, the file also records a **setup
fingerprint** of the game folder, so the other computer can check that it ends up with the same files.

??? tip "Store every mod in the file"
    The command line can store every mod in the file, so importing needs no downloads at all (the file is then
    much larger). Close the app first, then run
    `LilypadModManager as-main loadout export -l "<loadout id>" -o "<file>.lpd" --embed-all`
    (`LilypadModManager as-main loadouts list` shows the ids).
    The app's export button doesn't offer this yet. The mods keep their link to Nexus Mods on the other computer, so
    update checks work there. Setup files made with an older version of Lilypad don't hold that link: importing one
    warns you which mods lost it.

## Importing a setup file
1. Add the game on the new computer first (see [Managing Games](../gettingstarted/AddGames.md)).
2. Open :material-view-carousel: My Loadouts and click **Import setup file** on the "Create New Loadout" card.
3. Choose the `.lpd` file.
4. Name the new loadout. The name from the file is filled in; keep it or type another. A blank name isn't
   accepted, and **Cancel** stops the import before anything is downloaded or created.
5. A progress dialog shows while Lilypad downloads the mods it needs and creates the new loadout. This can
   take a few minutes; **Cancel** stops it there, and no loadout is created.
6. Apply the loadout to build the game folder.

Nexus Mods collections in the loadout keep their link to Nexus Mods (see [Collections](./Collections.md)).

??? info "Cyberpunk 2077 patch versions"
    For Cyberpunk 2077, Lilypad reads the patch from `Cyberpunk2077.exe` on both Windows and Linux/Proton. Export
    records that patch; import compares it with the receiving computer's patch and warns if it differs or cannot
    be read. You don't need to enter a version. If export can't read the executable's version, repair the game
    installation before trying again. This comparison does not change which files count as original.

??? info "The game version is unknown for another game"
    If the frozen file list database doesn't recognize the installed version of another game, the game card may
    show "Version: Unknown" and import may ask you to name it. You can leave it unknown and apply the loadout as
    usual.

??? note "Names the other computer allows but Windows doesn't"
    A setup exported from Linux can carry file names Windows refuses: names with a question mark, names that end in
    a dot or a space, or names Windows keeps for devices, such as `aux`. Windows would fail to apply the loadout
    because it can't create those files. Lilypad changes such names with `_` when it imports them, adds a number if
    another file already has the new name, and lists every rename it made as a warning after the import.

## Checking that two computers run the same setup
After applying an imported loadout, click the check button on its card ("Check that this game folder matches a
setup file") and choose the same setup file. Lilypad compares the game folder with the fingerprint in the file:

- **Same setup:** the folder has exactly the same files as the computer that exported it.
- **Setup differs:** Lilypad lists the missing, extra and changed files. You can still play; the check only
  warns, it never blocks you.

Saves are not part of a setup file.
