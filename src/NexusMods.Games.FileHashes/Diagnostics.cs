using JetBrains.Annotations;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.Generators.Diagnostics;
using NexusMods.Paths;

namespace NexusMods.Games.FileHashes;

public partial class Diagnostics
{
    private const string Source = "NexusMods.Games.FileHashes";

    [DiagnosticTemplate] 
    [UsedImplicitly] 
    internal static IDiagnosticTemplate GameFilesDoNotHaveSource = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 1))
        .WithTitle("Game files are not backed up")
        .WithSeverity(DiagnosticSeverity.Suggestion)
        .WithSummary("There are {FileCount} game files that do not have a backed up source")
        .WithDetails("""
We've detected that there are {FileCount} game files, totaling {Size}, that do not have a backed up source. This is not inherently a problem, and we will back up any files we need to replace. But any
changes made by you or a game store (such as GOG Galaxy, Steam, etc.) may render this loadout inoperable if these files are not first backed up. 
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddValue<Size>("Size")
            .AddValue<int>("FileCount")
        )
        .Finish();
    
    [DiagnosticTemplate] 
    [UsedImplicitly] 
    internal static IDiagnosticTemplate UndeployableLoadoutDueToMissingGameFiles = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 1))
        .WithTitle("Original Game Files Unavailable")
        .WithSeverity(DiagnosticSeverity.Warning)
        .WithSummary("Original contents unavailable for {FileCount} game file(s)")
        .WithDetails("""
At the last scan, Lilypad did not have a usable copy of the original contents for these {Game} files ({Size} total). A file may be absent or still have the same name with different contents, for example after another tool replaced it.

Apply may leave these paths missing or modified because Lilypad cannot restore the originals. This check does not determine whether the game can launch.

## What to Do
If the changes are intentional and the game works, you don't need to repair the installation just to clear this warning. If you need the originals back, back up your mods and check that {Store} is configured for the build you want to keep before using its verify or repair feature. Repair can overwrite intentional changes.

Files whose original contents are unavailable:

{Files}

""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddValue<Size>("Size")
            .AddValue<int>("FileCount")
            .AddValue<string>("Files")
            .AddValue<string>("Game")
            .AddValue<string>("Store")
        )
        .Finish();
}
