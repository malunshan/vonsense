#Requires -Version 7.2
param([string]$Rid, [string]$OutputDir, [switch]$Fixture)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$arch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if ($Rid -ne "win-$arch") { throw "Expected win-$arch, got $Rid" }
$component = if ($arch -eq 'arm64') { 'ARM64' } else { 'x86.x64' }
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -products * -latest -requires "Microsoft.VisualStudio.Component.VC.Tools.$component" -property installationPath
if (!$vs) { throw "Install Visual Studio C++ tools for $arch" }
$envLines = & cmd.exe /d /c "call `"$vs\VC\Auxiliary\Build\vcvarsall.bat`" $arch >nul && set"
if ($arch -eq 'arm64' -and ($LASTEXITCODE -or $envLines -notcontains 'VSCMD_ARG_TGT_ARCH=arm64')) {
    $envLines = & cmd.exe /d /c "call `"$vs\VC\Auxiliary\Build\vcvarsall.bat`" amd64_arm64 >nul && set"
}
if ($LASTEXITCODE) { throw 'vcvarsall failed' }
foreach ($line in $envLines) {
    if ($line -match '^([^=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2]) }
}
if ($env:VSCMD_ARG_TGT_ARCH -ne $arch) { throw 'Wrong MSVC target' }
$cl = (Get-Command cl.exe).Source
$dest = [IO.Directory]::CreateDirectory($OutputDir).FullName
$deadline = [DateTime]::UtcNow.AddMinutes(10)
while (!$lock) {
    try { $lock = [IO.File]::Open("$dest/build.lock", 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [IO.IOException] {
        if ([DateTime]::UtcNow -gt $deadline) { throw }
        Start-Sleep -Milliseconds 200
    }
}
$tmp = Join-Path $dest ([guid]::NewGuid())
try {
    $name = if ($Fixture) { 'invalid_language' } else { 'libtree-sitter-bundle' }
    $flags = @('/nologo','/TC','/std:c11','/utf-8','/O1','/bigobj','/Z7','/MT','/c','/D_CRT_SECURE_NO_WARNINGS')
    $files = if ($Fixture) { '../../tests/VonSense.Tests/invalid_language.c' } else { Get-Content sources.txt }
    $inputs = @($PSCommandPath)
    if ($Fixture) { $inputs += $files } else {
        $inputs += 'sources.txt','exports.def','vonsense_ts_bridge.c'
        $roots = @('vendor/tree-sitter/lib/src', 'vendor/tree-sitter/lib/include', 'grammars/typescript/common')
        $roots += $files | Where-Object { $_ -like 'grammars/*/parser.c' } | ForEach-Object { Split-Path $_ }
        $inputs += Get-ChildItem -LiteralPath $roots -Recurse -File |
            Where-Object Extension -in '.h','.c','.inc' | Sort-Object FullName | ForEach-Object FullName
        if (@($inputs | Where-Object { $_ -like '*parser.c' }).Count -lt 17) { throw 'Missing parser inputs' }
    }
    $links = git ls-files --stage -- vendor grammars
    if ($LASTEXITCODE) { throw 'Cannot read gitlinks' }
    $hashes = Get-FileHash -LiteralPath $inputs
    $key = "$Rid $cl $((Get-Item $cl).VersionInfo.FileVersion) $env:WindowsSDKVersion $flags $links $($hashes.Path) $($hashes.Hash)"
    $stamp = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key)))
    if ((Test-Path "$dest/$name.dll") -and (Test-Path "$dest/fingerprint") -and (Get-Content "$dest/fingerprint") -eq $stamp) {
        Write-Host "$name $Rid fingerprint cache hit"
        return
    }
    [void][IO.Directory]::CreateDirectory($tmp)
    $root = $PSScriptRoot
    $results = $files | ForEach-Object -ThrottleLimit 4 -Parallel {
        $src = Join-Path $using:root $_
        $obj = Join-Path $using:tmp (($_ -replace '[/\\.]','_') + '.obj')
        $info = [Diagnostics.ProcessStartInfo]::new($using:cl)
        $info.CreateNoWindow = $true
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $info.RedirectStandardError = $true
        foreach ($arg in @($using:flags) + @("/I$(Split-Path $src)","/I$using:root/vendor/tree-sitter/lib/include","/Fo$obj",$src)) { $info.ArgumentList.Add($arg) }
        $proc = [Diagnostics.Process]::Start($info)
        $stdout = $proc.StandardOutput.ReadToEndAsync()
        $stderr = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        if ($proc.ExitCode) { throw "$($stdout.Result) $($stderr.Result)" }
        $proc.Dispose()
        $obj
    }
    $objects = @($results | Sort-Object)
    if ($objects.Count -ne @($files).Count) { throw 'Native compilation failed' }
    $options = @()
    if (!$Fixture) { $options += '/DEF:exports.def' }
    if (!$Fixture) {
        $symbols = dumpbin /nologo /symbols @objects | ForEach-Object {
            if ($_ -match 'SECT\S+ .* External\s+\| (\w+)$') { $Matches[1] }
        }
        if ($LASTEXITCODE -or $symbols -cnotcontains 'ts_parser_new') { throw 'Cannot read dumpbin symbols' }
        $duplicates = $symbols | Group-Object -CaseSensitive | Where-Object Count -gt 1
        if ($duplicates) { throw "Duplicate globals: $($duplicates.Name)" }
    }
    & link.exe /NOLOGO /DLL /INCREMENTAL:NO "/OUT:$tmp/$name.dll" @options @objects
    if ($LASTEXITCODE) { throw 'Native link failed' }
    if (!$Fixture) {
        $actual = dumpbin /exports "$tmp/$name.dll" | ForEach-Object {
            if ($_ -match '^\s+\d+\s+[0-9A-F]+\s+[0-9A-F]{8}\s+(\w+)') { $Matches[1] }
        }
        $diff = Compare-Object (Get-Content exports.def | Select-Object -Skip 1) $actual -CaseSensitive
        if ($diff) { throw "Unexpected exports: $($diff | Out-String)" }
        Write-Host "$($objects.Count) objects, $($actual.Count) exports verified"
    }
    [IO.File]::Move("$tmp/$name.dll","$dest/$name.dll",$true)
    Set-Content "$dest/fingerprint" $stamp
} finally {
    if (Test-Path $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
    $lock.Dispose()
}
