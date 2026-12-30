# Cross-platform manifest behavior tests. No Windows SDK, Store credentials or signing calls.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scripts = Split-Path -Parent $PSScriptRoot
$root = Split-Path -Parent $scripts
. (Join-Path $scripts 'store-package-common.ps1')
. (Join-Path $scripts 'read-release-properties.ps1')
. (Join-Path $scripts 'release-common.ps1')
$store = Read-MuesliStoreIdentity -Path (Join-Path $root 'windows-native/store-identity.json')
$version = "$((Get-MuesliReleaseProperties -Root $root).Version).0"
$source = Join-Path $root 'windows-native/Muesli.Windows.WinUI/Package.appxmanifest'
$sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('muesli-store-test-' + [guid]::NewGuid().ToString('N'))
function Assert-True([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Assert-Rejected([scriptblock]$Action, [string]$Message) {
    try { & $Action | Out-Null } catch {
        Assert-True ($_.Exception.Message -like "*$Message*") "Unexpected failure: $($_.Exception.Message)"
        return
    }
    throw "Expected rejection containing: $Message"
}
try {
    New-Item -ItemType Directory -Path $scratch | Out-Null
    $path = Join-Path $scratch 'AppxManifest.xml'
    Copy-Item -LiteralPath $source -Destination $path
    Set-MuesliStoreManifestIdentity -ManifestPath $path -StoreIdentity $store
    [xml]$manifest = Get-Content -LiteralPath $path -Raw
    $manifest.Package.Identity.SetAttribute('ProcessorArchitecture', 'x64')
    Assert-MuesliStoreManifestIdentity -Manifest $manifest -StoreIdentity $store -ExpectedVersion $version
    Assert-True ($manifest.Package.Properties.DisplayName -eq 'Muesli: Voice & Meeting Notes') 'Ampersand/display name must round-trip through XML.'
    Assert-True ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -eq $sourceHash) 'Packaging must not modify the development manifest.'
    foreach ($field in @('Name', 'Publisher', 'Version', 'ProcessorArchitecture')) {
        $original = $manifest.Package.Identity.GetAttribute($field)
        $manifest.Package.Identity.SetAttribute($field, 'wrong')
        Assert-Rejected { Assert-MuesliStoreManifestIdentity -Manifest $manifest -StoreIdentity $store -ExpectedVersion $version } 'mismatch'
        $manifest.Package.Identity.SetAttribute($field, $original)
    }
    $manifest.Package.Properties.PublisherDisplayName = 'AppPublisher'
    Assert-Rejected { Assert-MuesliStoreManifestIdentity -Manifest $manifest -StoreIdentity $store -ExpectedVersion $version } 'PublisherDisplayName mismatch'
    $manifest.Package.Properties.PublisherDisplayName = $store.publisherDisplayName
    $manifest.Package.Applications.Application.VisualElements.DisplayName = 'Muesli'
    Assert-Rejected { Assert-MuesliStoreManifestIdentity -Manifest $manifest -StoreIdentity $store -ExpectedVersion $version } 'display name mismatch'
    $manifest.Package.Applications.Application.VisualElements.DisplayName = $store.displayName
    $manifest.Package.Identity.Version = '0.3.0.1'
    Assert-Rejected { Assert-MuesliStoreManifestIdentity -Manifest $manifest -StoreIdentity $store -ExpectedVersion '0.3.0.1' } 'final component'
    $manifest.Package.Identity.Version = $version
    Assert-MuesliManifestCapabilities -Manifest $manifest
    $capabilities = $manifest.Package.Capabilities.InnerXml
    $rescap = 'http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities'
    $manifest.Package.Capabilities.InnerXml = $capabilities + "<r:Capability xmlns:r='$rescap' Name='unvirtualizedResources' />"
    Assert-Rejected { Assert-MuesliManifestCapabilities -Manifest $manifest } 'not approved: Capability:unvirtualizedResources'
    foreach ($name in @('runFullTrust', 'microphone')) {
        $manifest.Package.Capabilities.InnerXml = $capabilities
        $node = $manifest.SelectSingleNode("//*[local-name()='Capabilities']/*[@Name='$name']")
        [void]$node.ParentNode.RemoveChild($node)
        Assert-Rejected { Assert-MuesliManifestCapabilities -Manifest $manifest } "missing a required capability"
    }
    $manifest.Package.Capabilities.InnerXml = $capabilities
    $properties = $manifest.SelectSingleNode("//*[local-name()='Properties']")
    foreach ($element in @('FileSystemWriteVirtualization', 'RegistryWriteVirtualization')) {
        $node = $properties.AppendChild($manifest.CreateElement('d', $element, 'http://schemas.microsoft.com/appx/manifest/desktop/windows10/6'))
        $node.InnerText = 'disabled'
        Assert-Rejected { Assert-MuesliManifestCapabilities -Manifest $manifest } 'normal write virtualization'
        [void]$properties.RemoveChild($node)
    }
    $invalidPath = Join-Path $scratch 'invalid.json'
    $invalid = $store | ConvertTo-Json | ConvertFrom-Json
    $invalid.publisher = 'CN=AppPublisher'
    $invalid | ConvertTo-Json | Set-Content -LiteralPath $invalidPath
    Assert-Rejected { Read-MuesliStoreIdentity -Path $invalidPath } 'Invalid Partner Center'
    $trxPath = Join-Path $scratch 'tests.trx'
    $trxText = '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><ResultSummary outcome="Completed"><Counters passed="2" failed="0" executed="2" notExecuted="1" error="0" timeout="0" aborted="0" /></ResultSummary></TestRun>'
    [IO.File]::WriteAllText($trxPath, $trxText)
    $counts = Read-MuesliPassingWindowsTestResults -Path $trxPath
    Assert-True ($counts.passed -eq 2 -and $counts.notExecuted -eq 1) 'TRX must preserve skipped test disclosure.'
    $adapterTrx = $trxText.Replace('notExecuted="1"', 'notExecuted="0" total="3"').Replace('</TestRun>', '<Results><UnitTestResult outcome="NotExecuted" /></Results></TestRun>')
    [IO.File]::WriteAllText($trxPath, $adapterTrx)
    $counts = Read-MuesliPassingWindowsTestResults -Path $trxPath
    Assert-True ($counts.notExecuted -eq 1) 'TRX must disclose skipped outcomes when the VSTest summary counter is zero.'
    foreach ($mutation in @(
        @('outcome="Completed"', 'outcome="Failed"'),
        @('failed="0"', 'failed="1"'),
        @('executed="2"', 'executed="0"'),
        @('aborted="0"', 'aborted="1"')
    )) {
        [IO.File]::WriteAllText($trxPath, $trxText.Replace($mutation[0], $mutation[1]))
        Assert-Rejected { Read-MuesliPassingWindowsTestResults -Path $trxPath } $(if ($mutation[0] -like 'aborted*') { 'aborted' } else { 'passing Windows test run' })
    }
    # MakePri's schema dump may include library resource maps as well as the application map.
    [xml]$priDump = '<PriInfo><ResourceMap name="Microsoft.UI.Xaml" /><ResourceMap name="MuesliHQ.MuesliVoiceMeetingNotes" /></PriInfo>'
    Assert-MuesliPriResourceMap -Dump $priDump -ExpectedName $store.packageName
    foreach ($badDump in @(
        '<PriInfo><ResourceMap name="Muesli.Windows" /></PriInfo>',
        '<PriInfo><ResourceMap name="mueslihq.mueslivoicemeetingnotes" /></PriInfo>',
        '<PriInfo />'
    )) {
        Assert-Rejected { Assert-MuesliPriResourceMap -Dump ([xml]$badDump) -ExpectedName $store.packageName } 'PRI resource-map identity mismatch'
    }
    $artifactRoot = Join-Path $scratch 'artifacts'
    foreach ($directory in @('msix', 'store', 'custom/nested')) {
        $packagePath = Join-Path $artifactRoot "$directory/package.msix"
        $relative = (Get-MuesliRelativePath -BasePath $artifactRoot -TargetPath $packagePath).Replace('\', '/')
        Assert-True ($relative -eq "$directory/package.msix") "Release artifact path must follow selected output directory: $directory"
    }
    $originalProfile = $env:USERPROFILE
    try {
        $env:USERPROFILE = Join-Path $scratch 'sdk-profile'
        $toolsRoot = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.windows.sdk.buildtools'
        foreach ($sdk in @('10.0.9.0', '10.0.28000.0')) {
            $directory = Join-Path $toolsRoot "fixture/bin/$sdk/x64"
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
            [IO.File]::WriteAllText((Join-Path $directory 'makepri.exe'), 'fixture')
        }
        $selected = Get-MuesliMakePriPath
        Assert-True ($selected -eq (Join-Path $toolsRoot 'fixture/bin/10.0.28000.0/x64/makepri.exe')) 'MakePri SDK selection must compare numeric versions.'
    } finally { $env:USERPROFILE = $originalProfile }
    # Exercise the actual native inventory under strict mode: catalog entries intentionally
    # select either exact file names OR patterns, so the other property may be absent.
    $nativeDir = Join-Path $scratch 'native'
    New-Item -ItemType Directory -Path $nativeDir | Out-Null
    foreach ($name in @('ExactNative.dll', 'PatternNative.dll')) { [IO.File]::WriteAllText((Join-Path $nativeDir $name), 'fixture native bytes') }
    $catalogPath = Join-Path $scratch 'catalog.json'
    $catalog = [ordered]@{
        publicPackage = @{ cpuProviderIncluded = $true; cudaProviderIncluded = $false }
        forbiddenPublicCudaFiles = @(); forbiddenPublicCudaDirectoryNames = @()
        components = @(
            @{ id = 'exact'; source = 'fixture'; version = '1'; license = 'MIT'; licenseFile = 'MIT.txt'; noticesHeading = 'fixture'; allowedInPublicWinX64 = $true; requiredInPublicWinX64 = $false; nativeFiles = @('ExactNative.dll') },
            @{ id = 'pattern'; source = 'fixture'; version = '1'; license = 'MIT'; licenseFile = 'MIT.txt'; noticesHeading = 'fixture'; allowedInPublicWinX64 = $true; requiredInPublicWinX64 = $false; nativeFilePatterns = @('^PatternNative\.dll$') }
        )
    }
    $catalog | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $catalogPath
    $nativeReportPath = Join-Path $scratch 'native-report.json'
    & (Join-Path $scripts 'generate-native-runtime-inventory.ps1') -PackageDirectory $nativeDir -CatalogPath $catalogPath -OutputPath $nativeReportPath
    $nativeReport = Get-Content -LiteralPath $nativeReportPath -Raw | ConvertFrom-Json
    Assert-True ($nativeReport.passed -and $nativeReport.nativeFileCount -eq 2) 'Exact and pattern catalog entries must both work under strict mode.'
    $shell = Join-Path $scratch 'Muesli.Windows.WinUI.dll'
    $platform = Join-Path $scratch 'Muesli.Windows.Platform.dll'
    $core = Join-Path $scratch 'Muesli.Windows.Core.dll'
    [IO.File]::WriteAllText($shell, 'RequestDownloadAndInstallStorePackageUpdatesAsync')
    [IO.File]::WriteAllText($platform, 'Platform')
    [IO.File]::WriteAllText($core, 'Core')
    Assert-MuesliStoreUpdater -Root $scratch
    foreach ($entry in @(@($core, 'SignedUpdateService'), @($platform, 'WindowsUpdateInstaller'))) {
        [IO.File]::WriteAllText($entry[0], $entry[1])
        Assert-Rejected { Assert-MuesliStoreUpdater -Root $scratch } 'Custom updater'
        [IO.File]::WriteAllText($entry[0], 'Clean')
    }
    [IO.File]::WriteAllText($shell, 'No updater')
    Assert-Rejected { Assert-MuesliStoreUpdater -Root $scratch } 'Missing native Store updater'
    Write-Host 'Store packaging behavioral tests passed (30 scenarios).'
} finally {
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
