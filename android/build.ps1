param(
    [Parameter(Mandatory)][string]$JnaAar,
    [string]$MihomoArm64,
    [string]$MihomoX64,
    [string]$JavaHome = $env:JAVA_HOME,
    [string]$AndroidSdk = $env:ANDROID_HOME,
    [string]$R8Jar,
    [string]$ZxingJar,
    [string]$SigningKey,
    [string]$GeoIp,
    [string]$GeoSite,
    [switch]$ValidateOnly
)
$ErrorActionPreference = 'Stop'
if (!$JavaHome) { $JavaHome = Join-Path $env:ProgramFiles 'Android\Android Studio\jbr' }
if (!$AndroidSdk) { $AndroidSdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk' }
$tools = Join-Path $AndroidSdk 'build-tools\34.0.0'
$platform = Join-Path $AndroidSdk 'platforms\android-34\android.jar'
$JnaAar = (Resolve-Path -LiteralPath $JnaAar).Path
if (!$ValidateOnly -and !$MihomoArm64 -and !$MihomoX64) { throw 'Provide at least one official Android Mihomo .gz.' }
if ([bool]$GeoIp -ne [bool]$GeoSite) { throw 'Provide GeoIp and GeoSite together.' }
if (!$ValidateOnly -and !$GeoIp) { throw 'Provide GeoIp and GeoSite for the APK routing assets.' }
$build = Join-Path $PSScriptRoot ('build\' + [Guid]::NewGuid().ToString('N'))
$classes = Join-Path $build 'classes'
$dex = Join-Path $build 'dex'
$stage = Join-Path $build 'stage'
$jna = Join-Path $build 'jna'
$assets = Join-Path $build 'assets'
$resourceDirectory = Join-Path $build 'mobile-res'
New-Item -ItemType Directory -Path $classes,$dex,$stage,$jna | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'res') -Destination $resourceDirectory -Recurse
$rawResources = Join-Path $resourceDirectory 'raw'
New-Item -ItemType Directory -Path $rawResources | Out-Null
$sharedRules = Join-Path (Split-Path -Parent $PSScriptRoot) 'rules\ikerRule.yaml'
Copy-Item -LiteralPath $sharedRules -Destination (Join-Path $rawResources 'iker_rule.yaml')
$licenseAssets = Join-Path $assets 'licenses'
New-Item -ItemType Directory -Path $licenseAssets | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'licenses\ZXing-LICENSE.txt') -Destination $licenseAssets
if ($GeoIp) {
    foreach ($geoAsset in @{ 'GeoIP.dat' = $GeoIp; 'GeoSite.dat' = $GeoSite }.GetEnumerator()) {
        $source = Get-Item -LiteralPath $geoAsset.Value
        if ($source -isnot [IO.FileInfo] -or $source.Length -le 0) { throw "Expected a non-empty $($geoAsset.Key) file." }
        Copy-Item -LiteralPath $source.FullName -Destination (Join-Path $rawResources ($geoAsset.Key.ToLowerInvariant()))
    }
}
[IO.Compression.ZipFile]::ExtractToDirectory($JnaAar, $jna)
$jar = Join-Path $jna 'classes.jar'
if (!(Test-Path -LiteralPath $jar)) { throw 'Expected classes.jar in the JNA Android AAR.' }
$zxingDigest = '8D8064C1636FDAEF7189DD9055C7D59950A8940A12F2293956446EC3C109FD82'
if (!$ZxingJar) {
    $dependencies = Join-Path $PSScriptRoot 'build\dependencies'
    $ZxingJar = Join-Path $dependencies 'zxing-core-3.5.3.jar'
    if (!(Test-Path -LiteralPath $ZxingJar)) {
        New-Item -ItemType Directory -Path $dependencies -Force | Out-Null
        $pendingJar = Join-Path $build 'zxing-core-3.5.3.jar'
        Invoke-WebRequest -Uri 'https://repo.maven.apache.org/maven2/com/google/zxing/core/3.5.3/core-3.5.3.jar' -OutFile $pendingJar -TimeoutSec 30
        if ((Get-FileHash -LiteralPath $pendingJar -Algorithm SHA256).Hash -ne $zxingDigest) { throw 'ZXing 3.5.3 checksum mismatch.' }
        Move-Item -LiteralPath $pendingJar -Destination $ZxingJar -Force
    }
}
$ZxingJar = (Resolve-Path -LiteralPath $ZxingJar).Path
if ((Get-FileHash -LiteralPath $ZxingJar -Algorithm SHA256).Hash -ne $zxingDigest) { throw 'ZXing 3.5.3 checksum mismatch.' }
function Run([string]$Exe, [string[]]$Arguments) {
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Command failed ($LASTEXITCODE): $Exe" }
}
$java = Join-Path $JavaHome 'bin'
$env:JAVA_HOME = $JavaHome
$env:Path = "$java;$env:Path"
$javaFiles = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.java' | ForEach-Object FullName)
Run "$java\javac.exe" (@('--release','11','-encoding','UTF-8','-cp',"$platform;$jar;$ZxingJar",'-d',$classes) + $javaFiles)
$classJar = Join-Path $build 'app-classes.jar'
[IO.Compression.ZipFile]::CreateFromDirectory($classes, $classJar)
$dexArguments = @('--release','--min-api','28','--lib',$platform,'--output',$dex,$classJar,$jar,$ZxingJar)
if (!$R8Jar) { $R8Jar = Join-Path (Split-Path (Split-Path $JavaHome)) 'Android Studio\plugins\android\lib\r8.jar' }
if (Test-Path -LiteralPath $R8Jar) {
    Run "$java\java.exe" (@('-cp',$R8Jar,'com.android.tools.r8.D8') + $dexArguments)
} else { Run "$tools\d8.bat" $dexArguments }
$compiled = Join-Path $build 'resources.zip'
Run "$tools\aapt2.exe" @('compile','--dir',$resourceDirectory,'-o',$compiled)
$unsigned = Join-Path $build 'unsigned.apk'
Run "$tools\aapt2.exe" @('link','-o',$unsigned,'-I',$platform,'--manifest',(Join-Path $PSScriptRoot 'AndroidManifest.xml'),'-A',$assets,$compiled)
if ($ValidateOnly) { Write-Output 'Validated: Java compilation, DEX and resource linking'; return }

function Install-Native([string]$Archive, [string]$Abi, [string]$Digest) {
    if (!$Archive) { return }
    $Archive = (Resolve-Path -LiteralPath $Archive).Path
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $Digest) {
        throw "Mihomo v1.19.34 digest mismatch ($Abi)"
    }
    $out = Join-Path $stage "lib\$Abi"
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    $source = [IO.File]::OpenRead($Archive)
    $stream = [IO.Compression.GZipStream]::new($source, [IO.Compression.CompressionMode]::Decompress)
    $destination = [IO.File]::Create((Join-Path $out 'libmihomo.so'))
    try { $stream.CopyTo($destination) } finally { $destination.Dispose(); $stream.Dispose(); $source.Dispose() }
    Copy-Item -LiteralPath (Join-Path $jna "jni\$Abi\libjnidispatch.so") -Destination $out
}
Install-Native $MihomoArm64 'arm64-v8a' '48A71FC6A68E2909587176E0AB7185D8F2FAC298FA96CCDACF30EA86AB2359B5'
Install-Native $MihomoX64 'x86_64' '99CE9A0226E12C718E749436D7AE0F35300B6E19F757EDD09994EFD1EAB5D2FF'
$archive = [IO.Compression.ZipFile]::Open($unsigned, [IO.Compression.ZipArchiveMode]::Update)
try {
    foreach ($entry in (Get-ChildItem -LiteralPath $dex -Filter '*.dex')) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $entry.FullName, $entry.Name) | Out-Null
    }
    foreach ($entry in (Get-ChildItem -LiteralPath $stage -File -Recurse)) {
        $relative = [IO.Path]::GetRelativePath($stage, $entry.FullName).Replace('\','/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $entry.FullName, $relative) | Out-Null
    }
} finally { $archive.Dispose() }
$aligned = Join-Path $build 'aligned.apk'
Run "$tools\zipalign.exe" @('-f','4',$unsigned,$aligned)
if (!$SigningKey) {
    $SigningKey = Join-Path $PSScriptRoot 'build\debug.keystore'
    if (!(Test-Path -LiteralPath $SigningKey)) {
        Run "$java\keytool.exe" @('-genkeypair','-keystore',$SigningKey,'-storepass','android','-keypass','android',
          '-alias','androiddebugkey','-dname','CN=PersonalTunnel Local Debug','-keyalg','RSA','-keysize','2048','-validity','10000')
    }
    $env:PERSONAL_TUNNEL_SIGNING_PASSWORD = 'android'
}
$apk = Join-Path $PSScriptRoot 'build\PersonalTunnel.apk'
Run "$tools\apksigner.bat" @('sign','--ks',$SigningKey,'--ks-pass','env:PERSONAL_TUNNEL_SIGNING_PASSWORD','--out',$apk,$aligned)
Run "$tools\apksigner.bat" @('verify','--verbose',$apk)
Write-Output $apk
