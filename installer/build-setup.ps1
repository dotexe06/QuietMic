# Builds release\QuietMic-<version>-setup.exe. Needs deep_filter.dll in the project folder (see README.md).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$version = [regex]::Match([IO.File]::ReadAllText("$PSScriptRoot\Installer.cs"), 'Version = "([^"]+)"').Groups[1].Value
$work = Join-Path ([IO.Path]::GetTempPath()) ("QuietMicSetup-" + [guid]::NewGuid())
$files = "$work\files"
New-Item -ItemType Directory -Force $files, "$root\release" | Out-Null

$refs = 'System.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.IO.Compression.dll' | ForEach-Object { "/reference:$_" }
$common = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/warn:4', "/win32icon:$root\QuietMic.ico") + $refs
$source = "$root\QuietMic.cs", "$PSScriptRoot\Installer.cs"

try {
    & $csc @common "/out:$files\QuietMic.exe" "$root\QuietMic.cs"
    if ($LASTEXITCODE) { throw 'QuietMic.exe failed to build' }
    & $csc @common '/main:QuietMic.Setup' "/out:$files\Uninstall.exe" @source
    if ($LASTEXITCODE) { throw 'Uninstall.exe failed to build' }
    Copy-Item "$root\deep_filter.dll", "$PSScriptRoot\THIRD-PARTY-LICENSE.txt" $files

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($files, "$work\payload.zip", 'Optimal', $false)
    $setup = "$root\release\QuietMic-$version-setup.exe"
    & $csc @common '/main:QuietMic.Setup' "/resource:$work\payload.zip,payload.zip" "/out:$setup" @source
    if ($LASTEXITCODE) { throw 'The setup file failed to build' }
    "Built $setup"
}
finally { Remove-Item -Recurse -Force $work }
