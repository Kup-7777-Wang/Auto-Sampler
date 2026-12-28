#requires -Version 7.0
# Run with WiX 4 and the matching WixToolset.Bal.wixext extension.
param(
    [string] $Wix = 'wix',
    [string] $Bal = 'WixToolset.Bal.wixext',
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '..\dist')
)
$ErrorActionPreference = 'Stop'
# WixStdBA hides Install when it opens Progress. Starting on a theme-only
# subpage would leave its labels and buttons over Progress and Success.
$theme = [xml](Get-Content -LiteralPath "$PSScriptRoot\AS160Theme.xml" -Raw)
$startButtons = $theme.SelectNodes("//*[local-name()='Button' and @Name='InstallButton']")
if ($startButtons.Count -ne 1 -or $startButtons[0].ParentNode.LocalName -ne 'Page' -or
    $startButtons[0].ParentNode.GetAttribute('Name') -ne 'Install') {
    throw 'The single WixStdBA InstallButton must be on the Install page.'
}

$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'Autosampler.csproj'
$props = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup
$version = $props.Version
$icon = Join-Path $root $props.ApplicationIcon
$work = Join-Path $root "obj\setup\$([guid]::NewGuid().ToString('N'))"
$publish = Join-Path $work 'publish'
$msi = Join-Path $work "AS160-$version-win-x64.msi"
$setup = Join-Path $OutputDirectory "AS160-Setup-$version-win-x64.exe"
New-Item -ItemType Directory -Force -Path $OutputDirectory, $work | Out-Null

dotnet publish $project -c Release -r win-x64 --self-contained true -o $publish -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE) { throw 'Failed to publish AS160' }

# Carry forward the notices for the runtime and serial-port libraries actually published.
$packages = $env:NUGET_PACKAGES ?? (Join-Path $HOME '.nuget\packages')
$libraries = (Get-Content "$publish\IonAutosampler.deps.json" -Raw | ConvertFrom-Json -AsHashtable).libraries.Keys
function Get-PackagePath([string] $Name) {
    $match = @($libraries | Where-Object { $_ -like "$Name/*" -or $_ -like "runtimepack.$Name/*" })
    if ($match.Count -ne 1) { throw "Cannot identify the published $Name package" }
    Join-Path $packages ($match[0] -replace '^runtimepack\.', '')
}
$core = Get-PackagePath 'Microsoft.NETCore.App.Runtime.win-x64'
$desktop = Get-PackagePath 'Microsoft.WindowsDesktop.App.Runtime.win-x64'
$ports = Get-PackagePath 'System.IO.Ports'
$licenses = New-Item -ItemType Directory -Path "$publish\licenses"
Copy-Item "$core\LICENSE.TXT" "$licenses\DotNet-License.txt"
Copy-Item "$core\THIRD-PARTY-NOTICES.TXT" "$licenses\DotNet-ThirdPartyNotices.txt"
Copy-Item "$desktop\LICENSE" "$licenses\WindowsDesktop-License.txt"
Copy-Item "$ports\THIRD-PARTY-NOTICES.TXT" "$licenses\SerialPorts-ThirdPartyNotices.txt"

# Keep the component GUIDs and HKCU key paths used by releases 1.0.0 and 1.0.1.
$identities = @{}
foreach ($item in Import-Csv -LiteralPath "$PSScriptRoot\Components.csv") {
    $identities[$item.Path] = $item
}
$components = [Collections.Generic.List[string]]::new()
function Get-DirectoryXml([string] $Path, [string] $Id) {
    $relative = [IO.Path]::GetRelativePath($publish, $Path)
    $identity = $identities[$relative]
    if (!$identity) { throw "Add a stable component ID and GUID for $relative to Components.csv" }
    $components.Add("<ComponentRef Id=""$($identity.Id)""/>")
    "<Component Id=""$($identity.Id)"" Guid=""$($identity.Guid)"" Bitness=""always64"">"
    foreach ($file in Get-ChildItem -LiteralPath $Path -File | Sort-Object Name) {
        $source = [Security.SecurityElement]::Escape($file.FullName)
        $main = if ($file.FullName -eq "$publish\IonAutosampler.exe") { 'Id="MainExe" ' } else { '' }
        "<File ${main}Source=""$source""/>"
    }
    "<RegistryValue Root=""HKCU"" Key=""Software\IonAutosampler\AS160\Install"" Name=""$($identity.Id)"" Type=""integer"" Value=""1"" KeyPath=""yes""/>"
    "<RemoveFolder Id=""Remove_$Id"" On=""uninstall""/>"
    '</Component>'
    foreach ($dir in Get-ChildItem -LiteralPath $Path -Directory | Sort-Object Name) {
        $childId = $Id + '_' + ($dir.Name -replace '[^A-Za-z0-9_]', '_')
        $name = [Security.SecurityElement]::Escape($dir.Name)
        "<Directory Id=""$childId"" Name=""$name"">"
        Get-DirectoryXml $dir.FullName $childId
        '</Directory>'
    }
}
$files = Get-DirectoryXml $publish 'INSTALLFOLDER'
$start = '<Include xmlns="http://wixtoolset.org/schemas/v4/wxs">'
Set-Content -Path "$work\Files.wxi" -Value (@($start) + $files + '</Include>') -Encoding utf8
Set-Content -Path "$work\Components.wxi" -Value (@($start) + $components.ToArray() + '</Include>') -Encoding utf8
$common = @('-arch', 'x64', '-pdbtype', 'none', '-d', "Product=$($props.Product)", '-d', "Version=$version", '-d', "Icon=$icon")
& $Wix build "$PSScriptRoot\Package.wxs" @common -i $work -o $msi
if ($LASTEXITCODE) { throw 'Failed to build MSI' }
& $Wix build "$PSScriptRoot\Bundle.wxs" @common -ext $Bal -d "Msi=$msi" -o $setup
if ($LASTEXITCODE) { throw 'Failed to build setup' }
Get-Item -LiteralPath $setup
