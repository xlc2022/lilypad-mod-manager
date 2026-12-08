# Getting Started

Before installing the app, please ensure that your PC meets the system requirements for both [this app](../SystemRequirements.md) and the game you are modding.

## Installation

Download the newest release from the [releases page](https://github.com/xlc2022/lilypad-mod-manager/releases):

- :fontawesome-brands-windows: Windows: `LilypadModManager-<version>-windows-x64-setup.exe`. Run it and follow the installer.
  The installer isn't signed yet, so Windows SmartScreen may warn you; choose "More info", then "Run anyway".
- :fontawesome-brands-linux: Linux: `LilypadModManager-<version>-linux-x64.AppImage`. Make it executable and run it, or
  add it to [Gear Lever](https://github.com/mijorus/gearlever) so it appears in your app menu and handles download links.

Each release also lists `SHA256SUMS` if you want to check the download.

[:fontawesome-brands-github: Releases](https://github.com/xlc2022/lilypad-mod-manager/releases){ .md-button .md-button--primary }

??? info "Running the AppImage on a Steam Deck"
    ### Steam Deck setup
    In order to run the AppImage file on a Steam Deck (or any other Linux system), follow the steps below.
    
    1. From the Steam Deck homepage, press the ++"Steam"++ button to open the menu and select "Power" -> "Switch to Desktop".
    ![The Steam Deck dashboard with the menu open.](../images/SteamDeckMenu.webp)
    2. Download the AppImage file from the link above.
    3. Open Dolphin file manager and select "Downloads" from the left menu.
    4. Locate the AppImage file in your downloads folder and open the "Properties" window for the file.
        - If you using a touchscreen, long press on the AppImage file to select it. Click "More" on the bottom toolbar and then "Properties".
        - If you are using the controller buttons, hover the cursor over the file and press ++"L2"++, then select "Properties" using ++"R2"++.
    5. In the properties window, switch to the "Permissions" tab and ensure the "Is executable" is checked, the click "Ok". <br/>
    ![The Properties window for the AppImage file with the "Is Executable" option highlighted.](../images/SteamDeckPropertiesPermissions.webp){ style="max-height: 400px" }

    6. Double-click the AppImage filed to launch the app. 
    

## Connect your Nexus Mods account

To get the most out of the app, we highly recommend signing in with your Nexus Mods account. If you don't have one yet, you can make one for free [here](https://users.nexusmods.com/register). 

When you first open the app, you will have the option to sign in. If you skipped this step you can always get started by clicking the "Log In" button in the top-right of the application. 

![The top bar navigation of the app while logged out.](../images/0.7.3/Topbar.webp)

On clicking the button, a new page will open in your default web browser where you will be asked to authorise the app to access your account. 

![The OAuth page requesting the user to grant the app access to their account.](../images/OAuthSignIn.webp)

You will then be prompted to open the app to complete the log in process. Most popular browsers have a "don't ask me again" option to avoid having to accept this message each time the website sends data to the app.

![The prompt shown in Google Chrome asking users to open an NXM link with the app](../images/OpenInAppBrowserPromptChrome.webp)

Congratulations, you are now logged in!
