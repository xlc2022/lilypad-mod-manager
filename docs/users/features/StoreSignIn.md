# Steam and GOG Sign-in

Lilypad can ask Steam or GOG for the list of files in your installed version of a game. That lets it tell the
game's own files apart from mods, even for game versions released after its built-in list of known versions
(which stopped being updated in September 2025). It never downloads or changes anything in your Steam or GOG
library.

Both sign-ins are optional and are buttons in the top bar. One sign-in covers all your games from that store.

## Steam
Click the Steam button in the top bar, or accept when Lilypad offers to check a game's files with Steam. Scan the
QR code with the Steam mobile app and approve the sign-in; the window closes by itself. When the sign-in expires,
Lilypad asks you to scan a new code.

Lilypad asks Steam only for the versions Steam says are installed in the game folder. If Steam is still
updating the game, or won't hand out the file list for your account, Lilypad tells you why right away and lets
you confirm a fresh install instead. Let Steam finish any update before adding a game.

## GOG
Lilypad can check the files of most GOG games without signing in. Sign in only if GOG asks for an account
before it lists the files of your version. Signing in opens GOG's page in your browser; afterwards the browser
sends you back to Lilypad through its download link handler (see
[Download/Login Issues](../faq/NexusModsDownloads.md) if that doesn't work).

## Signing out
Open the store's button in the top bar and sign out. Lilypad forgets the sign-in saved on this computer; your
games, mods and store library stay as they are. The sign-ins are stored only on this computer, under
`LilypadModManager` in your local app data folder.
