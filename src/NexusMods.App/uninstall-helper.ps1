param (
    # A JSON file (UTF-8) with the lists "Files", "Folders" and "FoldersIfEmpty"
    [Parameter(Mandatory=$true)][string]$ListPath
)

# Kill the App Client and Server
Stop-Process -Name "LilypadModManager" -Force -ErrorAction SilentlyContinue

# Note(Sewer) Ensure the process handles are freed, just in case.
Start-Sleep -Seconds 1

# Without -Encoding, Windows PowerShell takes the file for one in the system's old code page, and names with other
# letters would not be found. Without -LiteralPath, [ and ] in a name would be taken for a pattern.
$List = Get-Content -LiteralPath $ListPath -Raw -Encoding UTF8 | ConvertFrom-Json

foreach ($File in $List.Files) {
    if (Test-Path -LiteralPath $File) {
        Remove-Item -LiteralPath $File -Force -ErrorAction SilentlyContinue
    }
}

foreach ($Folder in $List.Folders) {
    if (Test-Path -LiteralPath $Folder) {
        Remove-Item -LiteralPath $Folder -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# These can hold files of the user
foreach ($Folder in $List.FoldersIfEmpty) {
    if ((Test-Path -LiteralPath $Folder) -and -not (Get-ChildItem -LiteralPath $Folder -Force)) {
        Remove-Item -LiteralPath $Folder -Force -ErrorAction SilentlyContinue
    }
}

Remove-Item -LiteralPath $ListPath -Force -ErrorAction SilentlyContinue
