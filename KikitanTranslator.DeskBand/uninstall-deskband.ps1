# Removes the per-user KikuVRCTan DeskBand registration.
# Disable the toolbar first (right-click taskbar -> Toolbars ->
# uncheck KikuVRCTan); Explorer keeps the DLL loaded until it
# restarts, so the file can only be replaced/deleted after that.
$clsid = '{215a1535-1691-4ef3-b08e-fe86b5e5f4c1}'
Remove-Item -Path "HKCU:\Software\Classes\CLSID\$clsid" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path 'HKCU:\Software\Classes\KikitanTranslator.DeskBand' -Recurse -Force -ErrorAction SilentlyContinue
Write-Host 'Unregistered KikuVRCTan DeskBand (per-user). Restart Explorer to unload the DLL.'
