# How to find the log files

To help troubleshoot issues with the app, it's important to be able to find and share you log files. 

## Open the logs folder from the app
!!! note "This option requires v0.5.3 or later."
To quickly open your logs folder, simply click the "View app logs" button from the help menu located in the top-right of the main window. 

![The top-right corner of the main window with the help menu expanded.](../images/0.8.2/OpenAppLogsButton.webp)

## :fontawesome-brands-windows: Windows
Log files for the app are located in `%LOCALAPPDATA%\LilypadModManager\Logs` on Windows. You can quickly find these files by following the steps below:

1. Press ++win+"R"++ to open the "Run" command box.
2. Paste `%LOCALAPPDATA%\LilypadModManager\Logs` into the Open field and press OK.
![The Run dialogue in Windows pre-filled with %LOCALAPPDATA%\LilypadModManager\Logs](../images/RunCommandLogsWindows.webp)
3. This will open the correct folder in a File Explorer window.
4. Identify that latest files starting with `nexusmods.app.main.` and ``nexusmods.app.slim.`. You can sort by "Date Modified" to make this easier.
5. Attach these files to your [GitHub issue](https://github.com/xlc2022/lilypad-mod-manager/issues/new/choose) by dragging and dropping them into the text field.


## :fontawesome-brands-linux: Linux
??? tip "Using the terminal"
    If you're familiar with the Linux Terminal, simply type `xdg-open file://$HOME/.local/state/LilypadModManager/Logs/` to browse to the correct location. 

Log files for the app are located in `~/.local/state/LilypadModManager/Logs` on Linux. You can quickly find these files by following the steps below:

1. Open your file explorer.
2. Press `Ctrl+L` to edit the file path.
3. In the input box, paste `~/.local/state/LilypadModManager/Logs/`.
    ![The file explorer in Ubuntu pre-filled with /home/mike/.local/state/LilypadModManager/Logs/](../images/RunCommandLogsLinux.webp)
4. Identify that latest files starting with `nexusmods.app.main.` and ``nexusmods.app.slim.`. You can sort by "Date Modified" to make this easier.
5. Attach these files to your [GitHub issue](https://github.com/xlc2022/lilypad-mod-manager/issues/new/choose) by dragging and dropping them into the text field.
