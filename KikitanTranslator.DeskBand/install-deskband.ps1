# Registers the KikuVRCTan DeskBand for the current user only
# (HKCU\Software\Classes, no admin). ExplorerPatcher must be using
# its Windows 10 taskbar style; the Windows 11 taskbar has no
# DeskBand support. After running this, right-click the taskbar ->
# Toolbars -> KikuVRCTan (open the menu twice if it is missing the
# first time). Restart Explorer if it still does not appear.
param(
    [string]$DllPath = (Join-Path $PSScriptRoot 'KikuVRCTan.DeskBand.dll')
)

$ErrorActionPreference = 'Stop'
$dll = (Resolve-Path $DllPath).Path
$clsid = '{215a1535-1691-4ef3-b08e-fe86b5e5f4c1}'
$catid = '{00021492-0000-0000-C000-000000000046}'
$base = "HKCU:\Software\Classes\CLSID\$clsid"

New-Item -Path $base -Force | Out-Null
Set-ItemProperty -Path $base -Name '(Default)' -Value 'KikuVRCTan'

$inproc = "$base\InprocServer32"
New-Item -Path $inproc -Force | Out-Null
Set-ItemProperty -Path $inproc -Name '(Default)' -Value 'mscoree.dll'
Set-ItemProperty -Path $inproc -Name 'ThreadingModel' -Value 'Apartment'
Set-ItemProperty -Path $inproc -Name 'Class' -Value 'KikitanTranslator.DeskBand.KikuDeskBand'
Set-ItemProperty -Path $inproc -Name 'Assembly' -Value 'KikuVRCTan.DeskBand, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null'
Set-ItemProperty -Path $inproc -Name 'RuntimeVersion' -Value 'v4.0.30319'
Set-ItemProperty -Path $inproc -Name 'CodeBase' -Value ([Uri]$dll).AbsoluteUri

New-Item -Path "$base\Implemented Categories\$catid" -Force | Out-Null

$progId = 'HKCU:\Software\Classes\KikitanTranslator.DeskBand'
New-Item -Path "$progId\CLSID" -Force | Out-Null
Set-ItemProperty -Path "$progId\CLSID" -Name '(Default)' -Value $clsid

Write-Host "Registered KikuVRCTan DeskBand (per-user) -> $dll"
Write-Host 'Enable it: right-click taskbar -> Toolbars -> KikuVRCTan.'
Write-Host 'Missing from the menu? Open the menu again, or restart Explorer.'
