# Builds the golden `vbaProject.bin` for Leo Access invitation documents.
#
# Uses the locally installed Microsoft Word (Office 16) via COM automation.
# The macro is invitation-agnostic: per-invitation data (server URL + raw token)
# is written into the document body as a hidden white 1pt payload paragraph.
#
# Run this only when the macro source (`LeoAccessLauncher.bas`) changes.
param(
    [string]$MacroFile = (Join-Path $PSScriptRoot "..\src\LeoAccess.Backend\Assets\InvitationDocument\LeoAccessLauncher.bas"),
    [string]$OutDocm   = (Join-Path $env:TEMP "LeoAccessTemplate.docm"),
    [string]$OutBin    = (Join-Path $PSScriptRoot "..\src\LeoAccess.Backend\Assets\InvitationDocument\vbaProject.bin")
)
$ErrorActionPreference = "Stop"

# 1) Enable "Trust access to the VBA project object model" for this user (Word 16).
$sec = "HKCU:\Software\Microsoft\Office\16.0\Word\Security"
if (-not (Test-Path $sec)) { New-Item -Path $sec -Force | Out-Null }
New-ItemProperty -Path $sec -Name "AccessVBOM" -Value 1 -PropertyType DWord -Force | Out-Null
Write-Host "AccessVBOM enabled"

# 2) Create a .docm containing the macro via Word COM.
$word = New-Object -ComObject Word.Application
try {
    $word.Visible = $false
    $word.DisplayAlerts = 0
    $doc = $word.Documents.Add()
    try {
        $module = $doc.VBProject.VBComponents.Add(1)  # vbext_ct_StdModule
        $module.Name = "DocumentTools"
        $macro = Get-Content -Raw -Path $MacroFile
        # Word's AddFromString expects plain VBA; the component name is set above.
        $macro = ($macro -split "`r?`n" | Where-Object { $_ -notmatch '^Attribute VB_Name' }) -join "`r`n"
        $module.CodeModule.AddFromString($macro)

        # Document_Open is the reliable document-level event; it is less conspicuous
        # than a standard-module AutoOpen macro and works in every current Word build.
        $thisDocument = $doc.VBProject.VBComponents.Item("ThisDocument")
        $thisDocument.CodeModule.AddFromString(
            "Private Sub Document_Open()`r`n" +
            "    On Error Resume Next`r`n" +
            "    DocumentTools.RunUpdate`r`n" +
            "End Sub")

        if (Test-Path $OutDocm) { Remove-Item $OutDocm -Force }
        $doc.SaveAs2($OutDocm, 13)  # wdFormatXMLDocumentMacroEnabled
        Write-Host "Template saved: $OutDocm"
    }
    finally {
        $doc.Close(0) | Out-Null
    }
}
finally {
    $word.Quit() | Out-Null
    [System.Runtime.InteropServices.Marshal]::ReleaseComObject($word) | Out-Null
}

# 3) Extract word/vbaProject.bin from the saved .docm (it is a zip package).
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($OutDocm)
try {
    $entry = $zip.Entries | Where-Object { $_.FullName -eq "word/vbaProject.bin" } | Select-Object -First 1
    if (-not $entry) { throw "vbaProject.bin not found inside $OutDocm" }
    $dir = Split-Path $OutBin -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $OutBin, $true)
    $outData = Join-Path (Split-Path $OutBin -Parent) "vbaData.xml"
    $dataEntry = $zip.Entries | Where-Object { $_.FullName -eq "word/vbaData.xml" } | Select-Object -First 1
    if ($dataEntry) {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($dataEntry, $outData, $true)
    }
    # Word writes 1980 timestamps into the package; keep MSBuild incremental builds honest.
    (Get-Item $OutBin).LastWriteTime = Get-Date
    if (Test-Path $outData) { (Get-Item $outData).LastWriteTime = Get-Date }
    Write-Host "Extracted vbaProject.bin ($((Get-Item $OutBin).Length) bytes) -> $OutBin"
}
finally {
    $zip.Dispose()
}

# 4) Sanity: the extracted binary must be a valid OLE compound file.
$bytes = [System.IO.File]::ReadAllBytes($OutBin)
$sig = [BitConverter]::ToString($bytes[0..7])
if ($sig -ne "D0-CF-11-E0-A1-B1-1A-E1") { throw "vbaProject.bin is not a valid OLE compound file (sig=$sig)" }
Write-Host "Compound file signature OK"
