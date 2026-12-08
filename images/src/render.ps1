# Turns every page in this folder into a PNG in the parent folder, at twice the CSS size.
# Needs Microsoft Edge. Run it from this folder: .\render.ps1
$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
$sizes = @{
    'architecture'      = '800,372'
    'message-sizes'     = '800,470'
    'delivery-and-cost' = '800,284'
    'alarm-pulses'      = '800,240'
    'network-freeze'    = '800,348'
    'cover'             = '800,600'
}
foreach ($name in $sizes.Keys) {
    $page = (Resolve-Path "$PSScriptRoot\$name.html").Path
    $png = Join-Path (Split-Path $PSScriptRoot -Parent) "$name.png"
    $arguments = @('--headless', '--disable-gpu', '--hide-scrollbars', '--force-device-scale-factor=2',
        "--window-size=$($sizes[$name])", "--screenshot=`"$png`"", "`"file:///$($page -replace '\\', '/')`"")
    Start-Process -FilePath $edge -ArgumentList $arguments -Wait -WindowStyle Hidden
    "$name.png"
}
