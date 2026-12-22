To help you get the most out of your modding experience, the app offers a Health Check system which runs diagnostics against your current loadout and presents potential problems along with recommended solutions. The extent of the diagnostics will vary by game. See [Games](../games/index.md) for details on specific diagnostics. 

# How does it work?
??? tip ":material-stethoscope: Suggest a diagnostic"
    If there's a diagnostic you think should be included with one of our supported games, please let us know on [GitHub](https://github.com/xlc2022/lilypad-mod-manager/issues/new/choose). 

Each time you make any change to your loadout, the app will run a number of game-specific checks to help catch common modding issues and offer solutions. The aim of this feature is to help inform you of know or potential issues that would cause problems with your mods or game. This can includes known incompatibilities, dangerous edits to game files, outdated mods, recommendations for the best experience and more. 

Diagnostics are divided into several types:

| Type | Description |
| --- | --- |
| :material-help-circle:{style="color:#93C5FD"} Suggestion | Offers an improvement to the user. This is not indicating a problem with the loadout. |
| :material-alert:{style="color:#FEF08A"} Warning | Highlights something that may affect the game or what Apply can restore. |
| :material-alert-circle:{style="color:#F87171"} Critical | Highlights an error in the loadout which will render the game unplayable. |

An **Original Game Files Unavailable** warning means Apply may leave the listed paths missing or modified. It does not mean the game cannot launch. A mod or an external tool can replace a file without changing its name. If those changes are intentional and the game works, don't run your store's repair feature just to clear the warning: it can overwrite them.

The page says that the check is still running until every check has finished. If a check itself fails, the page says so
instead of reporting that your loadout passed; the log file has the details.

When a diagnostic asks you to paste something elsewhere, such as Steam launch options, the text is shown in a box with a :material-content-copy: copy button. Click it to copy the text, then paste it where the diagnostic says. You can also select any text in a diagnostic with the mouse and copy it with ++ctrl+c++.

To get more information on the specific Health Check diagnostics for the game you are managing, please see the [Games](../games/index.md) section.

![A design mockup showing examples of multiple Health Check diagnostics](../images/0.7.2/HealthCheckExample.webp)
