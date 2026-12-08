# How the app manages files

Lilypad takes a slightly different approach to file management than other apps. File management systems in
apps carry with them a lot of caveats and side effects. VFS systems require API hooking and low level manipulation
of game internals which is hard to maintain and develop. Systems that use hard or soft links follow the restrictions of
the operating system and are often hard for users to understand. Lilypad uses a different approach, namely
content hashing. 

## What is content hashing?
Content hashing (also known as just hashing) is a method of calculating a unique fingerprint for a file. In the case of 
the app, this is a 64bit integer that is unique to the contents of a given file. This allows code to quickly determine
if two files are the same, or to communicate about the contents of the file, simply by using the hash value. 

When it comes to "cleaning" a game folder or determining the state of the game folder, the app needs to know
which files belong to your version of the game. It has three ways to find out:

- A built-in database of the files of known game versions. It came from Nexus Mods and stopped being updated in
  September 2025, so newer versions aren't in it.
- For newer versions, it asks the store: Steam's file lists (after a one-time [Steam sign-in](../features/StoreSignIn.md))
  or GOG's.
- If neither works, it asks you whether the folder is a fresh install.

If none of these is available, the app can't tell game files from files you added, so it never offers to clean
such a folder.

## Why does the app back up game files?
Occasionally, users may see a notice that the app attempted to back up a large amount of files. The above description of
the management process provides some context for this event. If Steam/GOG decides to update the game, it will modify almost
every file in the game folder, the app will see these changes, hash the files, and compare them to the hashes database. 
If the hashes have differed from the previous version, the app won't know what to do with the files. Thus, it will attempt
to back these files up so that they aren't lost if they are deleted or replaced. 

In user testing it's fairly common around the update of a game, to see a large number of these backups occuring. Steam/GOG
will update the game, the user will try to play the game via the app, and see `Backing up 80GB of files...`. This is 
concerning for users who are space constrained systems. 

## The limit on backing up game files
To protect against filling your disk, the app refuses to back up any batch of files over 2GB in size. This does
not affect installing large mods, only the backup of files that appeared outside of the app. If you see this
error after a game update, let the app check the new version with Steam or GOG (or confirm it's a fresh install)
and try again.

## FAQ - User advice
* **Q:** The app backed up a large amount of game files, what do I do?
  * Close the app.
  * Go to the archives folder for the app, normally `C:\Users\<user>\AppData\Local\LilypadModManager\DataModel\Archives`
    on Windows or `~/.local/share/LilypadModManager/DataModel/Archives` on Linux, and sort by file size. You should
    see a `.nx` file matching the size of the backed up game files.
  * Rename the file to a different extension or move it to another folder.
  * Restart the app and check that you can still mod and play the game. Wait a while before deleting the file,
    to be sure the app doesn't need it.
* **Q:** I'm getting an error that the app is trying to back up a large number of files, and refusing to do so.
  * If the game recently updated, open My Games and let the app check the new version with Steam or GOG, or confirm
    that it's a fresh install. If the error persists, [report an issue](https://github.com/xlc2022/lilypad-mod-manager/issues/new/choose) and attach your
    [log files](./LogFiles.md).
* **Q:** I'm trying to manage a game for the first time and I'm getting an error saying that the app is trying to back up files.
  * If you have previously installed files in the game folder, the app will attempt to back them up to prevent data loss.
  * Go to your game folder (via GOG or Steam) and delete all the mod files.
  * Now try to manage the game again.
  * Note: mod files are often scattered all around the game folders, so it's often best to delete the entire game folder
    and re-download the game from scratch.
