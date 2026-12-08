# Managing Games

In this guide, we'll cover adding and removing games in the app. 

## Adding a Game
!!! tip "Before you start"
    Modding with Lilypad works best on a completely clean game installation. It is highly recommended that you remove any existing mods/customisations from your game folder and re-verify the integrity of the game files using your game launcher (e.g. Steam/GOG Galaxy) before modding.

    If you're moving from another mod manager, check out our advice [here](./MovingToTheApp.md).

To get started, head to the home screen of the app by clicking the home button at the top of the spine on the left. From here, click the "My Games" option in the left menu. 

![The My Games screen with Stardew Valley, Cyberpunk 2077, Baldur's Gate 3 and Bannerlord unmanaged.](../images/0.7.2/AddGame.webp)

This page shows a list of games that are currently supported and those that are managed by the app currently. 

To add a game, simply click the "Add Game" button at the bottom of the game card.

![The My Games screen with Cyberpunk 2077 in the process of being added.](../images/0.6.0/AddingGameCyberpunk.webp)

While the spinner is displayed the app is taking a backup of the current state of the game files which will allow you to easily restore back to this state when you're finished modding. This can take a few seconds depending on the size of the game. 

Once the process is complete a new entry will be added to the spine menu on the left side.

### If the app doesn't recognise your game version
Lilypad knows the files of each game version from a database that stopped being updated in September 2025. For
newer game versions it checks with the store instead:

- **Steam:** Lilypad offers to check your files with Steam. This needs a one-time Steam sign-in with the Steam
  mobile app (scan a QR code). See [Steam and GOG sign-in](../features/StoreSignIn.md).
- **GOG:** Lilypad checks your files against GOG's file lists. Most games need no sign-in.
- **Otherwise:** Lilypad asks whether the folder is a fresh install. Answer "It's a fresh install" only if you
  haven't added any mods or other files to it; otherwise choose "I've added files".

Lilypad never offers to "clean" a folder of a version it doesn't recognise, so it won't delete files it isn't
sure about.

### If your game isn't found
Lilypad finds games installed with Steam, GOG (including Heroic on Linux), the Epic Games Store and Xbox where the
game supports them. For a copy anywhere else, click **Add a game from a folder** on the My Games page and choose
the game's folder. Lilypad tells you which game it found, and the game then gets a normal card with an "Add
game" button. A folder added by hand that a store later finds is shown only once.


## Removing a Game
!!! warning "Warning"
    Removing a game from the app will permanently delete any loadouts. This cannot be undone.

To stop managing a game with the app, click the home button at the top of the spine menu on the left, then select "My Games" in the left menu. This will open a screen with a list of both supported and managed games.

![The My Games screen with Stardew Valley and Cyberpunk 2077 managed.](../images/0.7.2/GameAdded.webp)

Click on the :material-delete-forever: icon on the game you wish to remove. This process may take a few second as the game is reverted back to the state it was in before you started modding it. Your mods are not deleted and will still be available in the Library section next time you manage the game. 

To completely remove Lilypad and all downloaded mods, please see [Uninstalling the app](../Uninstall.md).
