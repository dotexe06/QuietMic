# Builds QuietMic.exe with the C# compiler included in Windows.
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$icon = if (Test-Path "$PSScriptRoot\QuietMic.ico") { "/win32icon:$PSScriptRoot\QuietMic.ico" }
& $csc /nologo /target:winexe /platform:x64 /optimize+ /warn:4 `
    "/out:$PSScriptRoot\QuietMic.exe" $icon `
    /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
    "$PSScriptRoot\QuietMic.cs"
exit $LASTEXITCODE