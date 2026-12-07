param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^https://')]
    [string]$BaseUrl,

    [Parameter(Mandatory = $false)]
    [ValidatePattern('^https://')]
    [string]$LfsBaseUrl = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$filesRoot = Join-Path $root 'files'
$mods = @()

if (-not (Test-Path -LiteralPath $filesRoot)) {
    New-Item -ItemType Directory -Path $filesRoot -Force | Out-Null
}

foreach ($folder in (Get-ChildItem -LiteralPath $filesRoot -Directory)) {
    $metadataPath = Join-Path $folder.FullName 'mod.json'
    if (-not (Test-Path -LiteralPath $metadataPath)) {
        Write-Warning "Skipping $($folder.Name): mod.json is missing"
        continue
    }

    $metadata = Get-Content -LiteralPath $metadataPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $publishedFiles = @()
    foreach ($file in (Get-ChildItem -LiteralPath $folder.FullName -File | Where-Object { $_.Extension -in '.pak', '.sig' })) {
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        $relativeUrl = [Uri]::EscapeDataString($folder.Name) + '/' + [Uri]::EscapeDataString($file.Name)
        $fileBaseUrl = $BaseUrl
        if ($LfsBaseUrl) {
            $relativePath = 'files/' + $folder.Name + '/' + $file.Name
            $attribute = & git -C $root check-attr filter -- $relativePath 2>$null
            if ($LASTEXITCODE -eq 0 -and $attribute -match ': filter: lfs$') {
                $fileBaseUrl = $LfsBaseUrl
            }
        }
        $publishedFiles += [ordered]@{
            name = $file.Name
            url = $fileBaseUrl.TrimEnd('/') + '/' + $relativeUrl
            sha256 = $hash
            size = $file.Length
        }
    }

    if ($publishedFiles.Count -eq 0) {
        Write-Warning "Skipping $($folder.Name): no PAK/SIG files"
        continue
    }

    $mods += [ordered]@{
        id = [string]$metadata.id
        name = [string]$metadata.name
        description = [string]$metadata.description
        category = [string]$metadata.category
        version = [string]$metadata.version
        accent = [string]$metadata.accent
        files = $publishedFiles
    }
}

$manifest = [ordered]@{ schemaVersion = 1; mods = $mods }
$output = Join-Path $root 'manifest.json'
$json = $manifest | ConvertTo-Json -Depth 10
$utf8NoBom = New-Object System.Text.UTF8Encoding -ArgumentList $false
[System.IO.File]::WriteAllText($output, $json, $utf8NoBom)
Write-Host "Manifest created: $output" -ForegroundColor Green
Write-Host "Mods: $($mods.Count)"
