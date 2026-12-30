#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$archive = [IO.Path]::GetFullPath($Destination)
if ([IO.Path]::GetExtension($archive) -ne '.zip' -or (Test-Path -LiteralPath $archive)) {
    throw 'Choose a new .zip file. Existing releases are never overwritten.'
}
$temp = [IO.Directory]::CreateTempSubdirectory('wt-otp-pack-').FullName
try {
    $app = Join-Path $temp 'wt-otp'
    foreach ($project in @('wtop.csproj', 'gui/wtop-gui.csproj')) {
        dotnet publish (Join-Path $PSScriptRoot $project) -c Release -r win-x64 --self-contained true -p:DebugSymbols=false -p:DebugType=None -o $app
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for $project" }
    }
    foreach ($file in @('wtop.exe','wtop-gui.exe','wtop.dll','wtop-gui.dll','OpenConsole.exe','conpty.dll',
        'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll',
        'System.Windows.Forms.dll','coreclr.dll','locale/zh.json','locale/en.json','WindowsTerminal.LICENSE')) {
        if (!(Test-Path -LiteralPath (Join-Path $app $file) -PathType Leaf)) { throw "Missing $file" }
    }
    if (Test-Path -LiteralPath (Join-Path $app 'data')) { throw 'Unexpected application data' }
    $unexpected = Get-ChildItem -LiteralPath $app -Recurse -File |
        Where-Object { $_.Name -match '(^WTOP\.TestHost|^WorkspaceChecks|\.(bin|log|jsonl|pdb|vbs|ps1)$)' }
    if ($unexpected) { throw 'Unexpected files in staging' }

    $notices = New-Item -ItemType Directory -Path (Join-Path $app 'licenses')
    Copy-Item (Join-Path $PSScriptRoot 'gui/Web/vendor/*.LICENSE') $notices.FullName
    Move-Item -LiteralPath (Join-Path $app 'WindowsTerminal.LICENSE') $notices.FullName
    $assets = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'gui/obj/project.assets.json') | ConvertFrom-Json -AsHashtable
    foreach ($package in @('Microsoft.Web.WebView2', 'Microsoft.NETCore.App.Runtime.win-x64', 'Microsoft.WindowsDesktop.App.Runtime.win-x64')) {
        $key = $assets.libraries.Keys | Where-Object { $_ -like "$package/*" } | Select-Object -First 1
        $version = if ($key) { $key.Split('/')[1] } else {
            $config = Get-Content -Raw -LiteralPath (Join-Path $app 'wtop-gui.runtimeconfig.json') | ConvertFrom-Json
            ($config.runtimeOptions.includedFrameworks | Where-Object { $package.StartsWith($_.name) }).version
        }
        $dir = $assets.packageFolders.Keys | ForEach-Object {
            Join-Path $_ $package.ToLowerInvariant() $version
        } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if (!$dir) { throw "Cannot find license directory for $package" }
        Get-ChildItem -LiteralPath $dir -File |
            Where-Object { $_.Name -match '^(LICENSE|NOTICE|THIRD-PARTY-NOTICES)(\.txt)?$' } |
            ForEach-Object { Copy-Item -LiteralPath $_.FullName (Join-Path $notices.FullName "$package-$($_.Name)") }
    }
    $staged = Join-Path $temp 'release.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $staged, [IO.Compression.CompressionLevel]::Optimal, $true)
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($archive)) | Out-Null
    [IO.File]::Copy($staged, $archive, $false)
    Get-FileHash -LiteralPath $archive -Algorithm SHA256
}
finally {
    Remove-Item -LiteralPath $temp -Force -Recurse
}
