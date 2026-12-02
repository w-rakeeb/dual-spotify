param([string]$SpotifyPath = (Join-Path $env:APPDATA 'Spotify\Spotify.exe'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$project = Split-Path $PSScriptRoot -Parent
$work = Join-Path $project ('Verification\ClientPackage-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($work)
$assembly = [Reflection.Assembly]::LoadFile([IO.Path]::Combine($project,'Dual Spotify.exe'))
$runtime = $assembly.GetType('SpotifyClientPackage',$true)
$profile = Join-Path $work 'Secondary profile'
$updateDirectory = Join-Path $profile Update
$null = [IO.Directory]::CreateDirectory($updateDirectory)
$preferences = Join-Path $profile prefs
[IO.File]::WriteAllText($preferences,'keep saved profile state')
[IO.File]::WriteAllText((Join-Path $updateDirectory 'update.json'),'pending native update')
$protect = $runtime.GetMethod('ProtectUpdateDirectory')
$protect.Invoke($null,[object[]]@([string]$profile))
$protect.Invoke($null,[object[]]@([string]$profile))
$previousUpdates = @(Get-ChildItem -LiteralPath $profile -Directory -Filter 'Update.previous-*')
if ($previousUpdates.Count -ne 1 -or !(Test-Path -LiteralPath (Join-Path $previousUpdates[0].FullName 'update.json'))) {
    throw 'The pending update was not archived exactly once.'
}
$blocked = $false
try { [IO.File]::WriteAllText((Join-Path $updateDirectory 'update.json'),'new pending updater') }
catch [UnauthorizedAccessException] { $blocked = $true }
if (!$blocked -or [IO.File]::ReadAllText($preferences) -ne 'keep saved profile state') {
    throw 'Native updater writes were not blocked independently of profile data.'
}
'Verified pending native update migration and future write prevention for the selected Windows user.'
# The --mu=<SID> client stores pending installers outside the plain Spotify folder.
$local = Join-Path $work 'Local AppData'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$mu = Join-Path $local ('Spotify-' + $sid)
$other = Join-Path $local 'Spotify-unrelated-profile'
foreach ($folder in @($mu, (Join-Path $local 'Spotify'), $other)) {
    $null = [IO.Directory]::CreateDirectory((Join-Path $folder 'Update'))
    [IO.File]::WriteAllText((Join-Path $folder 'Update\update.json'),'pending installer')
    [IO.File]::WriteAllText((Join-Path $folder 'prefs'),'preserve settings')
}
$guard = $runtime.GetMethod('ProtectProfileUpdateDirectories')
$guard.Invoke($null,[object[]]@([string]$local))
$guard.Invoke($null,[object[]]@([string]$local))
foreach ($folder in @($mu, (Join-Path $local 'Spotify'))) {
    $archives = @(Get-ChildItem -LiteralPath $folder -Directory -Filter 'Update.previous-*')
    if ($archives.Count -ne 1 -or !(Test-Path (Join-Path $archives[0].FullName 'update.json'))) {
        throw 'The selected profile updater was not archived exactly once.'
    }
    $blocked = $false
    try { [IO.File]::WriteAllText((Join-Path $folder 'Update\update.json'),'new installer') }
    catch [UnauthorizedAccessException] { $blocked = $true }
    if (!$blocked -or [IO.File]::ReadAllText((Join-Path $folder 'prefs')) -ne 'preserve settings') {
        throw 'The profile guard failed to block updates while preserving settings.'
    }
}
[IO.File]::WriteAllText((Join-Path $other 'Update\update.json'),'unrelated updater still writable')
'Verified multi-user and legacy updater protection, idempotence, and unrelated-profile isolation.'
$package = Join-Path $work 'SpotifyClient.zip'
$client = Join-Path $work 'Client'
$null = [IO.Directory]::CreateDirectory($client)
[IO.File]::WriteAllText((Join-Path $client 'previous-sentinel.txt'),'preserve previous files')
$runtime.GetMethod('Create').Invoke($null,[object[]]@([string](Split-Path $SpotifyPath -Parent),[string]$package))
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $names = @($archive.Entries | ForEach-Object FullName)
    foreach ($forbidden in @('prefs','Users','ad-device-state','debug.log','update.json','wsock32.dll')) {
        if (@($names | Where-Object {$_ -eq $forbidden -or $_.StartsWith($forbidden+'/')}).Count) {throw 'Client package included data outside the application files.'}
    }
    if ('Spotify.exe' -notin $names -or 'client-manifest.json' -notin $names) {throw 'Client package is incomplete.'}
} finally { $archive.Dispose() }
$install = $runtime.GetMethod('Install')
$install.Invoke($null,[object[]]@([string]$package,[string]$client,$false))
if (!$runtime.GetMethod('Complete').Invoke($null,[object[]]@([string]$client))) {throw 'The prepared client did not install.'}
if ((Get-FileHash -LiteralPath (Join-Path $client 'Spotify.exe')).Hash -ne (Get-FileHash -LiteralPath $SpotifyPath).Hash) {throw 'Client executable does not match signed source.'}
if (!@(Get-ChildItem -LiteralPath $work -Directory -Filter 'Client.previous-*' | Where-Object {Test-Path -LiteralPath (Join-Path $_.FullName 'previous-sentinel.txt')}).Count) {throw 'Repair discarded the original folder.'}
# Keep the executable version and required filenames intact while breaking a runtime file.
$dll = Join-Path $client 'Spotify.dll'
$expected = (Get-FileHash -LiteralPath $dll).Hash
[IO.File]::WriteAllText($dll,'damaged file')
if (!$runtime.GetMethod('Complete').Invoke($null,[object[]]@([string]$client))) {throw 'The fixture must still look complete.'}
$saved = $install.Invoke($null,[object[]]@([string]$package,[string]$client,$false))
if ($saved -or (Get-FileHash -LiteralPath $dll).Hash -eq $expected) {throw 'An ordinary same-version update unexpectedly rewrote the client.'}
$saved = $install.Invoke($null,[object[]]@([string]$package,[string]$client,$true))
if (!$saved -or (Get-FileHash -LiteralPath $dll).Hash -ne $expected) {throw 'Repair did not replace damaged files at the same version.'}
$interrupted = "$client.previous-$([guid]::NewGuid().ToString('N'))"
[IO.Directory]::Move($client,$interrupted)
[IO.Directory]::SetLastWriteTimeUtc($interrupted,[DateTime]::UtcNow.AddSeconds(1))
$runtime.GetMethod('RestoreInterruptedInstall').Invoke($null,[object[]]@([string]$client))
if ((Get-FileHash -LiteralPath $dll).Hash -ne $expected) {throw 'Interrupted installation restored the wrong runtime.'}
if ([IO.File]::ReadAllText($preferences) -ne 'keep saved profile state') {throw 'Repair changed profile preferences.'}
'Verified same-version repair and recovery after an interrupted client swap.'
foreach($name in '../Spotify.exe','Apps/../prefs','Users/credentials','locales/en-US.pak:stream','Apps/xpui.spa.','/Spotify.exe','wsock32.dll') {
    if ($runtime.GetMethod('Allowed').Invoke($null,[object[]]@([string]$name))) {throw "Unsafe package path accepted: $name"}
}
$malicious = Join-Path $work 'Traversal.zip'
$bad = [IO.Compression.ZipFile]::Open($malicious,'Create')
try {
    $entry = $bad.CreateEntry('client-manifest.json')
    $writer = [IO.StreamWriter]::new($entry.Open())
    try {$writer.Write('{"../escape.txt":"bad"}')} finally {$writer.Dispose()}
    $entry = $bad.CreateEntry('../escape.txt')
    $writer = [IO.StreamWriter]::new($entry.Open())
    try {$writer.Write('rejected')} finally {$writer.Dispose()}
} finally {$bad.Dispose()}
$blocked = $false
try {$install.Invoke($null,[object[]]@([string]$malicious,[string]$client,$true))}
catch {$blocked = $_.Exception.InnerException -is [IO.IOException]}
if (!$blocked -or (Test-Path -LiteralPath (Join-Path $work 'escape.txt'))) {throw 'Unsafe package was extracted.'}
$corrupted = Join-Path $work 'Checksum.zip'
$bad = [IO.Compression.ZipFile]::Open($corrupted,'Create')
try {
    foreach($fixture in @(@('client-manifest.json','{"Spotify.exe":"0000"}'),@('Spotify.exe','tampered client'))) {
        $writer = [IO.StreamWriter]::new($bad.CreateEntry($fixture[0]).Open())
        try {$writer.Write($fixture[1])} finally {$writer.Dispose()}
    }
} finally {$bad.Dispose()}
$blocked = $false
try {$install.Invoke($null,[object[]]@([string]$corrupted,[string]$client,$true))}
catch {$blocked = $_.Exception.InnerException -is [IO.IOException]}
if (!$blocked) {throw 'Corrupted application files were accepted.'}
if (!(Test-Path -LiteralPath (Join-Path $client 'Spotify.exe'))) {throw 'Failed install changed the existing client.'}
'Verified signed client copy, account-data exclusion, incomplete-install recovery, and rejection of unsafe ZIP paths and corrupt checksums.'
