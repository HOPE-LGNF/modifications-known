#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExePath,
    [Parameter(Mandatory)][string]$Tag
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$generator = Join-Path $PSScriptRoot 'ReleaseManifest/bin/Release/net8.0/ReleaseManifest.dll'
$PSNativeCommandUseErrorActionPreference = $false # Invalid input must return a non-zero exit code.
$exe = [IO.FileInfo]::new([IO.Path]::GetFullPath($ExePath, $PWD.ProviderPath))
$sha = (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
$version = $Tag.Substring(1)

function Assert-Manifest([string]$path, [string]$name) {
    $dir = [IO.Path]::GetDirectoryName($path)
    dotnet $generator --verify (Join-Path $dir $name) $Tag $dir
    if ($LASTEXITCODE -ne 0) { throw 'Manifest differs from the release tool output.' }
    $bytes = [IO.File]::ReadAllBytes($path)
    if ($bytes[0] -ne 0x7b) { throw 'Expected JSON starting with { without a BOM.' }
    $json = [Text.UTF8Encoding]::new($false, $true).GetString($bytes) | ConvertFrom-Json
    $asset = $json.assets.'win-x64'
    $url = "https://github.com/HOPE-LGNF/modifications-known/releases/download/$Tag/$name"
    if ($json.schemaVersion -isnot [long] -or $json.schemaVersion -ne 1 -or
        $json.version -cne $version -or $json.tag -cne $Tag -or $json.channel -cne 'stable' -or
        $asset.url -cne $url -or $asset.sha256 -cne $sha -or
        $asset.size -isnot [long] -or $asset.size -ne $exe.Length) {
        throw "Manifest does not match $name"
    }
}

# Check the exact pair produced by the CI step or the maintainer.
Assert-Manifest (Join-Path $exe.DirectoryName 'latest.json') $exe.Name
$work = $exe.Directory.CreateSubdirectory([IO.Path]::GetRandomFileName())
try {
    Push-Location -LiteralPath $work.FullName
    try {
        $other = if ($exe.Name -ceq 'ModificationsKnown.exe') { "ModificationsKnown-$Tag-win-x64.exe" } else { 'ModificationsKnown.exe' }
        [IO.File]::Copy($exe.FullName, (Join-Path $work.FullName $other))
        dotnet $generator "./$other" $Tag './out'
        if ($LASTEXITCODE -ne 0) { throw 'Failed to generate the alternate filename manifest.' }
        $manifest = Join-Path $work.FullName 'out/latest.json'
        Assert-Manifest $manifest $other
        $good = [IO.File]::ReadAllText($manifest)
        $tampered = $work.CreateSubdirectory('tampered')
        foreach ($badJson in @(
            $good.Replace('schemaVersion', 'SchemaVersion'),
            $good.Replace('"channel":', '"prerelease":true,"channel":'),
            $good.Replace('"channel":', '"channel":"preview","channel":'),
            $good.PadRight(65537)
        )) {
            [IO.File]::WriteAllText((Join-Path $tampered.FullName 'latest.json'), $badJson)
            dotnet $generator --verify "./$other" $Tag $tampered.FullName 2>$null
            if ($LASTEXITCODE -ne 1) { throw 'Expected rejection of a modified manifest.' }
        }

        function Assert-Rejected([string]$file, [string]$testTag) {
            dotnet $generator $file $testTag './invalid' 2>$null
            if ($LASTEXITCODE -ne 1 -or (Test-Path -LiteralPath './invalid/latest.json')) {
                throw "Expected rejection of $file for $testTag"
            }
        }

        foreach ($bad in @('v0.7.0-beta', "$Tag-preview.1", "$Tag+build", $version, "V$version", "v0$version", "$Tag.0", "$Tag/../x", "$Tag`n")) {
            Assert-Rejected $exe.FullName $bad
        }
        $wrong = if ($Tag -ceq 'v1.2.3') { 'v1.2.4' } else { 'v1.2.3' }
        $fixed = if ($other -ceq 'ModificationsKnown.exe') { $other } else { $exe.FullName }
        Assert-Rejected $fixed $wrong
        Assert-Rejected "./out/../$other" $Tag
        $copy = Join-Path $work.FullName $other
        foreach ($name in @('Other.exe', "ModificationsKnown-$wrong-win-x64.exe", "ModificationsKnown-$Tag-preview-win-x64.exe", 'ModificationsKnown #.exe')) {
            $next = Join-Path $work.FullName $name
            [IO.File]::Move($copy, $next)
            $copy = $next
            Assert-Rejected $name $Tag
        }
        $fake = $work.CreateSubdirectory('fake')
        $badExe = Join-Path $fake.FullName 'ModificationsKnown.exe'
        [IO.File]::WriteAllBytes($badExe, @())
        Assert-Rejected $badExe $Tag
        [IO.File]::WriteAllText($badExe, 'MZ unrelated data')
        Assert-Rejected $badExe $Tag
    }
    finally { Pop-Location }
}
finally { $work.Delete($true) }
Write-Host "Verified $Tag ($($exe.Length) bytes, SHA-256 $sha) and rejection cases."
exit 0
